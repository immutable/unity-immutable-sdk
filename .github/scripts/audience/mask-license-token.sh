#!/bin/bash
# Masks the access token prefix and the partly hidden serial that Unity's license
# client prints, because the Actions logs and artifacts are public. With no
# arguments it filters stdin to stdout (line by line, so a live log stays live);
# with file arguments it rewrites each file in place. A missing file is skipped. A
# file that cannot be rewritten, or still holds a license line afterwards, prints
# ::error:: with its name (never its content) and the script exits 1.
#
# Line shapes:
#   [Licensing::Module] Successfully updated the access token <10 chars>...
#   [Licensing::Module] Serial number assigned to: "<partly hidden serial>"
# The serial is also printed as "assigned to (masked):" and in "returned ULF
# license with serial number :", so those are masked too.
# Keep the patterns in step with mask-license-token.ps1.

set -uo pipefail

mask() {
  LC_ALL=C sed -u -E \
    -e 's/(updated the access token )[^[:space:]]+/\1<redacted>/' \
    -e 's/(Serial number assigned to( \(masked\))?: |ULF license with serial number : )[^[:cntrl:]]*/\1<redacted>/'
}

if [ "$#" -eq 0 ]; then
  mask
  exit 0
fi

tmp="$(mktemp)"
trap 'rm -f "$tmp"' EXIT
status=0
for f in "$@"; do
  [ -f "$f" ] || continue
  # Shell errors are silenced so the output carries the file name only.
  if ! { mask <"$f" >"$tmp"; } 2>/dev/null; then
    echo "::error::Could not read $f to mask the license token and serial"
    status=1
    continue
  fi
  # An already masked file is left alone, so one that cannot be written is fine.
  cmp -s "$tmp" "$f" && continue
  # cat keeps the original owner and mode, which mv from mktemp would not.
  if ! { cat "$tmp" >"$f"; } 2>/dev/null; then
    echo "::error::Could not mask the license token and serial in $f"
    status=1
    continue
  fi
  # Read it back, so a file that was only partly rewritten still fails.
  { mask <"$f" >"$tmp"; } 2>/dev/null
  if ! cmp -s "$tmp" "$f"; then
    echo "::error::A license line is still in $f after masking"
    status=1
  fi
done
exit "$status"
