#!/bin/bash
# Runs the audience PlayMode tests on macOS. Captures Player.log into artifacts/.
# Surfaces Unity compile errors as ::error:: annotations.
# Workflow caller: .github/workflows/test-audience-sample-app.yml (playmode job).
#
# Inputs (env): UNITY_PATH (set by install-unity-macos.sh), TARGET.

set -uo pipefail

LOG=artifacts/unity.log
RESULTS="$(pwd)/artifacts/test-results.xml"

mkdir -p artifacts

workspace="$(pwd)"
log_root="$HOME/Library/Logs"

# Test players built in this workspace. A timeout or cancel never runs a job's
# cleanup, so a player from an earlier job can outlive it and hold the player
# connection ports, and the next player then never reports back.
workspace_players() {
  local pid
  for pid in $(pgrep -f "PlayerWithTests" 2>/dev/null); do
    ps -p "$pid" -o command= 2>/dev/null | grep -qF "$workspace/" && echo "$pid"
  done
}

copy_player_logs() {
  [ -d "$log_root" ] || return 0
  find "$log_root" -name "Player.log" -mmin -120 2>/dev/null | while IFS= read -r f; do
    cp "$f" "artifacts/Player-$(basename "$(dirname "$f")").log" 2>/dev/null || true
  done
}

# Names only: the runner is shared, and command lines can carry other jobs' credentials.
: > artifacts/processes-before.txt
running="$(pgrep -f "Unity|PlayerWithTests" 2>/dev/null | paste -sd, -)"
[ -z "$running" ] || ps -o pid,ppid,etime,comm -p "$running" >> artifacts/processes-before.txt 2>/dev/null
for pid in $(workspace_players); do
  echo "stopping stale test player $pid" | tee -a artifacts/processes-before.txt
  kill "$pid" 2>/dev/null || true
done

# Copy the player log while Unity runs. A job that times out is killed before
# any later step, so a copy made only at the end would never exist.
(while true; do sleep 15; copy_player_logs; done) &
mirror_pid=$!
trap 'kill "$mirror_pid" 2>/dev/null || true' EXIT

# Tee Unity stdout to artifacts/unity.log so the annotation step has a file
# to scan; pipefail propagates Unity's exit code through tee.
"$UNITY_PATH" \
  -batchmode -nographics \
  -projectPath examples/audience \
  -runTests \
  -testPlatform "$TARGET" \
  -testResults "$RESULTS" \
  -logFile - 2>&1 | tee "$LOG"
test_rc=${PIPESTATUS[0]}

# Player runs as a separate process; copy its Player.log so HTTP traces and
# OnError fires are captured. Glob across companies and products.
copy_player_logs

# Leave no player behind for the next job.
for pid in $(workspace_players); do
  kill "$pid" 2>/dev/null || true
done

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
