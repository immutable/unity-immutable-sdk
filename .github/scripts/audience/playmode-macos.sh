#!/bin/bash
# Runs the audience PlayMode tests on macOS. Captures Player.log into artifacts/.
# Surfaces Unity compile errors as ::error:: annotations.
# Workflow caller: .github/workflows/test-audience-sample-app.yml (playmode job).
#
# Inputs (env): UNITY_PATH (set by install-unity-macos.sh), TARGET,
# PLAYMODE_TIMEOUT_MINUTES (optional, default 10).
#
# A run that outlives the timeout is killed and fails with exit code 124.
# A passing run takes under 3 minutes. GitHub's job timeout does not reliably
# stop a hung player on this runner.

set -uo pipefail

LOG=artifacts/unity.log
RESULTS="$(pwd)/artifacts/test-results.xml"

mkdir -p artifacts

workspace="$(pwd)"
timeout_min="${PLAYMODE_TIMEOUT_MINUTES:-10}"
case "$timeout_min" in
  '' | . | *[!0-9.]* | *.*.*) timeout_min=10 ;;
esac
timeout_sec="$(awk -v m="$timeout_min" 'BEGIN { s = int(m * 60); print (s < 1 ? 1 : s) }')"

# The test player is started outside Unity's process tree, so it is found by
# name and by this job's workspace path.
workspace_players() {
  local pid
  for pid in $(pgrep -f "PlayerWithTests" 2>/dev/null); do
    ps -p "$pid" -o command= 2>/dev/null | grep -qF "$workspace/" && echo "$pid"
  done
}

descendants() {
  local child
  for child in $(pgrep -P "$1" 2>/dev/null); do
    echo "$child"
    descendants "$child"
  done
}

# Stops this workspace's Unity, its children and its test players. Other
# workspaces on the shared runner are left alone.
stop_workspace_processes() {
  local pid pids
  pids="$(
    for pid in $(pgrep -f -- "-testResults $RESULTS" 2>/dev/null); do
      echo "$pid"
      descendants "$pid"
    done
    workspace_players
  )"
  [ -n "$pids" ] || return 0
  echo "stopping $(echo "$pids" | wc -w | tr -d ' ') process(es) left in this workspace"
  for pid in $pids; do kill "$pid" 2>/dev/null; done
  sleep 5
  for pid in $pids; do
    kill -0 "$pid" 2>/dev/null && kill -9 "$pid" 2>/dev/null
  done
  return 0
}

# A cancelled or timed-out run never reaches its own cleanup, and a player left
# behind holds the player connection ports, so the next player never reports back.
stop_workspace_processes

timed_out="$(mktemp)"
watchdog_pid=""

trap '
  [ -z "$watchdog_pid" ] || kill "$watchdog_pid" 2>/dev/null
  stop_workspace_processes
  rm -f "$timed_out"
' EXIT
trap 'exit 143' INT TERM

# macOS has no timeout command. The sleep is a child of the subshell, so the
# subshell's TERM trap has to stop it or it would outlive the job.
(
  sleeper=""
  trap 'kill "$sleeper" 2>/dev/null; exit 0' TERM
  sleep "$timeout_sec" &
  sleeper=$!
  wait "$sleeper" || exit 0
  echo 1 >"$timed_out"
  echo "::error::PlayMode run timed out after $timeout_min minutes and was killed"
  stop_workspace_processes
) &
watchdog_pid=$!

# Tee Unity stdout to artifacts/unity.log so the annotation step has a file
# to scan; pipefail propagates Unity's exit code through tee. It runs in the
# background so a cancel signal is handled while waiting.
(
  {
    "$UNITY_PATH" \
      -batchmode -nographics \
      -projectPath examples/audience \
      -runTests \
      -testPlatform "$TARGET" \
      -testResults "$RESULTS" \
      -logFile - 2>&1 | tee "$LOG"
    unity_rc=${PIPESTATUS[0]}
  } 2>/dev/null
  exit "$unity_rc"
) &
wait $!
test_rc=$?

if [ -s "$timed_out" ]; then
  wait "$watchdog_pid" 2>/dev/null
  test_rc=124
else
  kill "$watchdog_pid" 2>/dev/null
  wait "$watchdog_pid" 2>/dev/null
fi
watchdog_pid=""

# Player runs as a separate process; copy its Player.log so HTTP traces and
# OnError fires are captured. Glob across companies and products.
src="$HOME/Library/Logs"
if [ -d "$src" ]; then
  find "$src" -name "Player.log" 2>/dev/null | while IFS= read -r f; do
    cp "$f" "artifacts/Player-$(basename "$(dirname "$f")").log" 2>/dev/null || true
  done
fi

# Promote Unity compile errors to ::error:: annotations. Sanitize '::' so log
# lines containing workflow commands cannot terminate the annotation early.
if [ -f "$LOG" ]; then
  grep -E '(error CS[0-9]+:|Compilation failed:)' "$LOG" | sort -u | while IFS= read -r line; do
    trimmed="${line#"${line%%[![:space:]]*}"}"
    sanitized="${trimmed//::/%3A%3A}"
    echo "::error::$sanitized"
  done || true
fi

exit "$test_rc"
