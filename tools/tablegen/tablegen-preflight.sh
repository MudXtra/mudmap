#!/usr/bin/bash
# The Q6 preflight (DESIGN-B r3 §4.1 as r3.1 and r3.2 amend it). Never installed and never run from a checkout: the Q6
# command (DEPLOY-CHECKLIST.md, "The Q6 command") copies it into a private folder, checks it against its literal anchor,
# and runs that copy. It runs no git and reads nothing outside the private folder except through the driver's Q6 code.
#   tablegen-preflight.sh --private <dir> --commit <40 hex> --generator-sha256 <64 hex> --unit <name> --started <text>
#                         [--tables-dir t1-v<N>] [--live-repointed]
set -euo pipefail
umask 077
private= ; args=()
while (( $# )); do
  case $1 in
    --private) private=${2-}; shift 2 ;;
    --commit|--generator-sha256|--unit|--tables-dir|--started) args+=("$1" "${2-}"); shift 2 ;;
    --live-repointed) args+=("$1"); shift ;;
    *) echo "Q6 FAILED: arguments: unknown argument: $1"; exit 5 ;;
  esac
done
[[ -n "${XDG_RUNTIME_DIR:-}" && "$private" == "$XDG_RUNTIME_DIR"/mm-q6.* && "$private" != */../* ]] \
  || { echo "Q6 FAILED: private: --private is not a mm-q6.* folder under \$XDG_RUNTIME_DIR"; exit 5; }
[[ -d "$private" && ! -L "$private" && "$(/usr/bin/stat -c '%u %a' -- "$private")" == "$(/usr/bin/id -u) 700" ]] \
  || { echo "Q6 FAILED: private: --private is not a 0700 folder owned by this user"; exit 5; }
exec /usr/bin/python3 -I "$private/driver.py" --q6 --private "$private" "${args[@]}"
