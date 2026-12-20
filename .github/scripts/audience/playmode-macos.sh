#!/bin/bash
# Runs the audience PlayMode tests on macOS. Captures Player.log into artifacts/.
# Surfaces Unity compile errors as ::error:: annotations.
# Workflow caller: .github/workflows/test-audience-sample-app.yml (playmode job).
#
# Inputs (env): UNITY_PATH (set by install-unity-macos.sh), TARGET,
# PLAYMODE_TIMEOUT_MINUTES (optional, default 5).
#
# A run that outlives the timeout is killed and fails with exit code 124.
# The slowest passing run took 144 s, so 5 minutes leaves margin and a hung
# player ties up the shared runner for less time. Before the kill, the watchdog
# prints diagnostics (capped at 35 s) of the stalled player and the Mac. The
# logs are public, so apart from the job's own paths, nothing names an app,
# display, user or what blocks sleep, and UUIDs and emails are masked.

set -uo pipefail

LOG=artifacts/unity.log
RESULTS="$(pwd)/artifacts/test-results.xml"

mkdir -p artifacts

workspace="$(pwd)"
timeout_min="${PLAYMODE_TIMEOUT_MINUTES:-5}"
case "$timeout_min" in
  '' | . | *[!0-9.]* | *.*.*) timeout_min=5 ;;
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

workspace_pids() {
  local pid
  for pid in $(pgrep -f -- "-testResults $RESULTS" 2>/dev/null); do
    echo "$pid"
    descendants "$pid"
  done
  workspace_players
}

# Stops this workspace's Unity, its children and its test players. Other
# workspaces on the shared runner are left alone.
stop_workspace_processes() {
  local pid pids
  pids="$(workspace_pids)"
  [ -n "$pids" ] || return 0
  echo "stopping $(echo "$pids" | wc -w | tr -d ' ') process(es) left in this workspace"
  for pid in $pids; do kill "$pid" 2>/dev/null; done
  sleep 5
  for pid in $pids; do
    kill -0 "$pid" 2>/dev/null && kill -9 "$pid" 2>/dev/null
  done
  return 0
}

# A cancelled run never reaches its own cleanup, and a leftover player holds the
# player connection ports, so the next player never reports back.
stop_workspace_processes

# Runs a command for at most $2 seconds and prints the first ($4 is head) or last
# ($4 is tail) $3 lines of its output. A failure or a timeout only shortens it.
diag() {
  local title="$1" secs="$2" max="$3" keep="$4" out pid i
  shift 4
  out="$(mktemp)"
  echo "::group::diagnostics: $title"
  (ulimit -f 4096; exec "$@") >"$out" 2>&1 &
  pid=$!
  for ((i = 0; i < secs * 5; i++)); do
    kill -0 "$pid" 2>/dev/null || break
    sleep 0.2
  done
  if kill "$pid" 2>/dev/null; then
    sleep 1
    kill -9 "$pid" 2>/dev/null
  fi
  wait "$pid" 2>/dev/null
  # Masking runs before the cut so an ID split at column 300 is not left behind.
  "$keep" -n "$max" "$out" |
    sed -E -e 's/[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}/<uuid>/g' \
      -e 's/[[:alnum:]._%+-]+@[[:alnum:].-]+\.[[:alpha:]]{2,}/<email>/g' |
    cut -c1-300 | sed -E 's/^([^[:alnum:]]*)::/\1%3A%3A/'
  rm -f "$out"
  echo "::endgroup::"
  return 0
}

# Other owners name the user's apps and what they do ("on a call"), so they are
# dropped whole. A line that is not an owner is kept only before the first owner.
assertions_filter='
  /^Listed by owning process:/ { owners = 1; print; next }
  /^[[:space:]]*pid [0-9]+\((powerd|WindowServer|screensharingd|caffeinate|Unity|PlayerWithTests)\):/ {
    owners = 1; sub(/ *named:.*/, ""); print; next }
  /^[[:space:]]*pid [0-9]+\(/ { owners = 1; next }
  !owners { print }'

# shellcheck disable=SC2016  # the sh -c scripts expand in the child shell
collect_diagnostics() {
  local player pids
  player="$(workspace_players | head -n 1)"
  pids="$(workspace_pids | sort -un | paste -s -d , -)"
  if [ -n "$player" ]; then
    diag "sample of player $player" 14 150 head sample "$player" 5 -file /dev/stdout
  else
    echo "diagnostics: no player process found in this workspace"
  fi
  # "sleep prevented by" names the apps that block sleep, so that tail is cut.
  diag "pmset -g, without what blocks sleep" 2 40 head \
    sh -c 'pmset -g | sed -E -e "$1" -e "$2"' _ \
    's/ *\([^()]*prevented by.*$//' '/prevented by/d'
  diag "pmset -g assertions, allowlisted owners only" 2 60 head \
    sh -c 'pmset -g assertions | awk "$1"' _ "$assertions_filter"
  diag "who, without user names or hosts" 1 20 head \
    sh -c "who | sed -E 's/^[^ ]+ +//; s/ *\\([^)]*\\)\$//'"
  diag "console owner, without the name" 1 5 head sh -c '
    c="$(stat -f%Su /dev/console)"
    if [ "$c" = "$(id -un)" ]; then echo "the job user"
    elif [ "$c" = root ]; then echo "root (login window)"
    else echo "another user"; fi'
  # Allowlist plus a deny filter. Heading lines are left out because they can be
  # free text, such as the name of an AirPlay or Sidecar display.
  diag "displays, without names, serial numbers or IDs" 5 40 head sh -c \
    "system_profiler SPDisplaysDataType |
      grep -E 'Display Type|Connection Type|Resolution|Main Display|Mirror|Online' |
      grep -viE 'serial|uuid|vendor|product'"
  # Shows whether, and how often, the display link drops and comes back.
  diag "WindowServer hot plug events, last 10m" 8 6 head sh -c '
    ev="$(/usr/bin/log show --last 10m --style compact --predicate "$1" 2>&1)" ||
      { echo "log show failed"; exit 0; }
    ev="$(echo "$ev" | grep -i "hot plug")"
    echo "events: $(echo "$ev" | grep -c .)"
    [ -z "$ev" ] || echo "$ev" | tail -n 5' _ \
    'process == "WindowServer" AND eventMessage CONTAINS[c] "hot plug"'
  [ -z "$pids" ] || diag "workspace processes" 1 40 head \
    ps -o pid,ppid,stat,etime,%cpu,command -p "$pids"
  diag "log show, player only, last 3m" 8 80 tail \
    /usr/bin/log show --last 3m --style compact \
    --predicate 'processImagePath CONTAINS "PlayerWithTests"'
  return 0
}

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
  # A diagnostic stuck on the wedged player must not delay the kill.
  collect_diagnostics &
  diag_pid=$!
  for ((i = 0; i < 175; i++)); do
    kill -0 "$diag_pid" 2>/dev/null || break
    sleep 0.2
  done
  # Close the group a cut-off diagnostic left open.
  if kill -0 "$diag_pid" 2>/dev/null; then
    kill "$diag_pid" 2>/dev/null
    echo "::endgroup::"
  fi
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
