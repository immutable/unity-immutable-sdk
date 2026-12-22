#!/bin/bash
# Audience SDK PlayMode test runner for Linux: in-container body.
# Runs inside the unityci/editor:ubuntu-X-linux-il2cpp-3 container.
# Caller: .github/scripts/audience/playmode-linux.sh (host-side docker wrapper).

set -uo pipefail

LOG=/github/workspace/artifacts/unity.log
ACTIVATION_LOG=/tmp/audience-unity-activation.log
RESULTS=/github/workspace/artifacts/test-results.xml
PROJECT=/github/workspace/examples/audience
# Unity prints a license token prefix and serial into its log; the logs are public.
MASK="$(dirname "$0")/mask-license-token.sh"

test_rc=1

activate_license() {
  unity-editor -batchmode -nographics -quit \
    -username "$UNITY_EMAIL" \
    -password "$UNITY_PASSWORD" \
    -serial   "$UNITY_SERIAL" \
    -logFile - 2>&1 | "$MASK" | tee "$ACTIVATION_LOG" || true

  if grep -qE "License activation has failed|\[Licensing::Client\] Error: Code [0-9]+" "$ACTIVATION_LOG"; then
    echo "::error::Unity license activation failed."
    exit 1
  fi
  if ! grep -qE "Successfully activated the entitlement license" "$ACTIVATION_LOG"; then
    echo "::error::Unity license activation: no success marker in log."
    exit 1
  fi
}

run_tests_with_watchdog() {
  # Unity logs to stdout and the mask writes the artifact, so no unmasked copy is
  # ever on disk, even if the run is killed midway. Unity gets a fifo rather than
  # a pipeline so $! is Unity's own pid, whose exit code the script reports.
  local pipe
  pipe="$(mktemp -u /tmp/audience-unity-log.XXXXXX)"
  mkfifo "$pipe"
  "$MASK" <"$pipe" | tee "$LOG" &
  local sink_pid=$!

  # xvfb-run gives Unity a virtual X display. UI Toolkit needs GLX + render;
  # llvmpipe in the image provides software OpenGL so no GPU is needed.
  # -force-glcore skips the Unity 6 Vulkan init and matches the Unity 2021.3 default path.
  xvfb-run -a --server-args="-ac +extension GLX +render -noreset" -- \
    unity-editor \
      -batchmode \
      -force-glcore \
      -screen-fullscreen 0 \
      -screen-width 320 \
      -screen-height 240 \
      -projectPath "$PROJECT" \
      -runTests \
      -testPlatform StandaloneLinux64 \
      -testResults "$RESULTS" \
      -logFile - >"$pipe" 2>&1 &
  local unity_pid=$!

  # Watchdog (vs fixed timeout) because per-version run length varies wildly:
  # Unity 2021.3 cells finish in ~2 min, Unity 6 in ~22 min, and Unity 6 has a
  # known post-test shutdown hang. SIGTERM 30 s after "Test run completed" so
  # each cell exits as soon as its suite finishes. 40 min hard cap as fallback.
  local deadline=$((SECONDS + 2400))
  local flush_deadline=0
  local kill_reason=""
  while kill -0 "$unity_pid" 2>/dev/null; do
    if [ "$SECONDS" -ge "$deadline" ]; then
      kill_reason="hard-cap-40m"
      break
    fi
    if [ "$flush_deadline" -eq 0 ] && grep -q "Test run completed" "$LOG" 2>/dev/null; then
      flush_deadline=$((SECONDS + 30))
      echo "[watchdog] saw \"Test run completed\" at ${SECONDS}s; SIGTERM after 30s flush window"
    fi
    if [ "$flush_deadline" -gt 0 ] && [ "$SECONDS" -ge "$flush_deadline" ]; then
      kill_reason="flush-window-elapsed"
      break
    fi
    sleep 5
  done

  if [ -n "$kill_reason" ]; then
    echo "[watchdog] sending SIGTERM to Unity (reason: $kill_reason)"
    kill -TERM "$unity_pid" 2>/dev/null || true
    # 15 s grace, then SIGKILL.
    for _ in 1 2 3; do
      kill -0 "$unity_pid" 2>/dev/null || break
      sleep 5
    done
    if kill -0 "$unity_pid" 2>/dev/null; then
      echo "[watchdog] SIGTERM not honored, sending SIGKILL"
      kill -KILL "$unity_pid" 2>/dev/null || true
    fi
  fi

  wait "$unity_pid" 2>/dev/null
  test_rc=$?
  # A child that outlived Unity can hold the pipe open, so the wait is bounded.
  for _ in 1 2 3 4 5; do
    kill -0 "$sink_pid" 2>/dev/null || break
    sleep 1
  done
  kill "$sink_pid" 2>/dev/null
  rm -f "$pipe"
  if [ "$kill_reason" = "hard-cap-40m" ]; then
    echo "::warning::Unity hit the 40 min hard cap without logging \"Test run completed\". Inspect Player.log."
  fi
}

capture_player_log() {
  # Player runs in a separate process from the editor; copy its Player.log so
  # HTTP traces and OnError fires are captured. Only this project's own folder,
  # because the artifact is public. Unity rewrites some characters in these
  # names, so a rename can miss the log, but it never copies another product's.
  local settings="$PROJECT/ProjectSettings/ProjectSettings.asset" co pr
  co="$(sed -n 's/^  companyName: //p' "$settings" 2>/dev/null | tr -d '\r')"
  pr="$(sed -n 's/^  productName: //p' "$settings" 2>/dev/null | tr -d '\r')"
  if [ -n "$co" ] && [ -n "$pr" ]; then
    cp "/root/.config/unity3d/$co/$pr/Player.log" "/github/workspace/artifacts/Player-${co}-${pr}.log" 2>/dev/null || true
  fi
}

return_license() {
  # Always return the seat to keep the activation pool from exhausting on reruns.
  unity-editor -batchmode -nographics -quit -returnlicense -logFile - 2>&1 | "$MASK" || true
}

activate_license
run_tests_with_watchdog
capture_player_log
return_license

# Unity exits 2 on test failure or inconclusive; propagate so the step fails.
exit "$test_rc"
