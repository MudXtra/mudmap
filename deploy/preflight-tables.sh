#!/usr/bin/env bash
# The table preflight before every swap, rollback included (design r2 §4 must 4, §7, as superseded by §12.3 and §13.4).
# It runs the image's OWN strict reader (`--check-tables`, which never calls the loader) by image ID, as the compose user,
# on the compose mount, with --read-only --network none. Run it on the production host, immediately before `up -d` (§12.3: repeated
# within 5 minutes of the swap, never between 03:00 and 04:30 CST).
#
#   deploy/preflight-tables.sh --image <sha256:id> --recorded-id <IMAGE_ID file> --tables <host table root>
#       The image to swap in. Its ID must equal the recorded one (the value from RESULT.md, copied into the deploy
#       packet; §13.4 item 3), and it must exist locally under exactly that ID. Its --check-identity runs first (so an
#       image without the check modes fails at once), then --check-tables reads <root>/<its own identity folder>.
#
#   deploy/preflight-tables.sh --legacy --image <rollback id> --checker <sha256:id> --checker-recorded-id <IMAGE_ID file>
#                              --tables <host table root>
#       The rollback check for the one allowlisted image without check modes: 28981e2805b9 (LEGACY_IMAGE_ID below). The
#       new image (the checker, itself verified against its record) runs `--check-tables --legacy-identity <28981e2's
#       identity> --flat` against the flat set, as the rollback image's user (§12.3 "Rollback check"). Residual, stated:
#       this is the new code's strict reader with the old identity, not the old binary; the old server's own health
#       (components Ready, componentsStale 0) is read separately just before the swap.
#
# Options for both: --target <path in the container> (default /mnt/mudmaps-tables-ro, the compose mount), --user
# <uid:gid> (default 1654:1654, the compose user; the image's configured user must equal it).
# Exit: 0 pass; 1 refused or failed (the reason on standard error); 2 usage. Torn snapshots are retried inside
# --check-tables (3 times, 30 s apart); this script does not retry.
set -euo pipefail

LEGACY_IMAGE_ID=sha256:0a81aaafd0f234877d344ef48c0c8f2cc943e12e2499839440223604fe3adf41  # mudmaps:28981e2805b9-g0.9.108
LEGACY_IDENTITY=1/28981e2805b938e7d51d9d3d72f2236d118e1888
CHECK_TIMEOUT=${PREFLIGHT_CHECK_TIMEOUT:-600}

die() { echo "preflight-tables: refused: $*" >&2; exit 1; }
usage() { echo "preflight-tables: usage: $*" >&2; exit 2; }

legacy=0 image= recorded= checker= checker_recorded= tables= target=/mnt/mudmaps-tables-ro user=1654:1654
while (( $# )); do
  case $1 in
    --legacy) legacy=1; shift ;;
    --image|--recorded-id|--checker|--checker-recorded-id|--tables|--target|--user)
      (( $# >= 2 )) || usage "$1 needs a value"
      case $1 in
        --image) image=$2 ;; --recorded-id) recorded=$2 ;; --checker) checker=$2 ;;
        --checker-recorded-id) checker_recorded=$2 ;; --tables) tables=$2 ;; --target) target=$2 ;; --user) user=$2 ;;
      esac
      shift 2 ;;
    *) usage "unknown argument $1" ;;
  esac
done
[[ -n $image && -n $tables ]] || usage "--image and --tables are required"
[[ $tables == /* && -d $tables && ! -L $tables ]] || die "--tables is not an absolute directory (and not a link)"
[[ $target =~ ^/[A-Za-z0-9._/-]+$ && $target != *..* ]] || usage "--target is not a plain absolute path"
[[ $user =~ ^[0-9]+:[0-9]+$ ]] || usage "--user is not <uid>:<gid>"

id_ok() { [[ $1 =~ ^sha256:[0-9a-f]{64}$ ]]; }

# The image exists locally under exactly this ID (never a tag) and runs as the compose user.
local_image() {
  local id=$1 got cfg
  got=$(docker image inspect --format '{{.Id}}' "$id" 2>/dev/null) || die "image $id is not loaded"
  [[ $got == "$id" ]] || die "image $id resolves to $got"
  cfg=$(docker image inspect --format '{{.Config.User}}' "$id")
  [[ $cfg == "$user" ]] || die "image $id runs as '$cfg', not the compose user $user"
}

# The ID equals the recorded one (the reviewed value), read strictly.
on_record() {
  local id=$1 file=$2 rec
  [[ -n $file && -f $file && ! -L $file ]] || die "no record file for $id"
  rec=$(head -c 200 "$file" | tr -d '\n')
  id_ok "$rec" || die "the record $file does not hold an image ID"
  [[ $rec == "$id" ]] || die "image $id is not on record ($file holds $rec)"
}

run_checked() {
  local id=$1; shift
  timeout --kill-after=10 "$CHECK_TIMEOUT" docker run --rm --read-only --network none --user "$user" \
    --cap-drop ALL --security-opt no-new-privileges:true --pids-limit 256 \
    --mount "type=bind,source=$tables,target=$target,readonly" "$id" "$@"
}

# An image's check modes, proved before the long run: --check-identity must print an identity.
identity_of() {
  local id=$1 out
  out=$(timeout --kill-after=10 60 docker run --rm --read-only --network none --user "$user" --cap-drop ALL \
        --security-opt no-new-privileges:true "$id" --check-identity) || die "image $id has no working --check-identity"
  sed -n 's/^identity \(1\/v[1-9][0-9]*\)$/\1/p' <<<"$out" | head -1
}

if (( legacy )); then
  [[ $image == "$LEGACY_IMAGE_ID" ]] || die "legacy mode is allowed only for the 28981e2805b9 image ($LEGACY_IMAGE_ID)"
  [[ -n $checker && -n $checker_recorded ]] || usage "--legacy needs --checker and --checker-recorded-id"
  id_ok "$checker" || die "--checker is not an image ID"
  [[ $checker != "$LEGACY_IMAGE_ID" ]] || die "the checker must be the new image"
  on_record "$checker" "$checker_recorded"
  local_image "$image"     # the rollback image is loaded and its user is the compose user: the check runs as it
  local_image "$checker"
  ident=$(identity_of "$checker")
  [[ -n $ident ]] || die "image $checker printed no identity"
  echo "preflight-tables: legacy check of the flat set for $image, by $checker ($ident) as $user"
  run_checked "$checker" --check-tables --tables "$target" --legacy-identity "$LEGACY_IDENTITY" --flat \
    || die "the flat set failed the strict check (rollback image $image)"
  echo "preflight-tables: pass (legacy, $image)"
  exit 0
fi

[[ -z $checker && -z $checker_recorded ]] || usage "--checker belongs to --legacy"
id_ok "$image" || die "--image is not an image ID (sha256:<64 hex>); tags are never used"
[[ $image != "$LEGACY_IMAGE_ID" ]] || die "the 28981e2805b9 image has no --check-tables; use --legacy"
on_record "$image" "$recorded"
local_image "$image"
ident=$(identity_of "$image")
[[ -n $ident ]] || die "image $image printed no identity"
echo "preflight-tables: $image reads ${ident} as $user from $tables at $target"
run_checked "$image" --check-tables --tables "$target" || die "the tables failed the strict check for $image"
echo "preflight-tables: pass ($image, $ident)"
