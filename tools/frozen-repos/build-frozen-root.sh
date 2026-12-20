#!/usr/bin/env bash
# Builds a frozen clone root for the test suite (item 20): every repository in pins.txt cloned from the
# local clones' own objects (no network) and checked out at its pinned commit on its branch, so OracleTests and every
# test that reads MUDMAPS_REPOS_ROOT see the same trees whatever the live clones have pulled since.
#
#   tools/frozen-repos/build-frozen-root.sh OUT [SOURCE]
#     OUT     a new or empty directory (for example /mnt/mudmaps/tmp/frozen-repos)
#     SOURCE  the live clones (default /mnt/mudmaps/InternalRepos); only read, never written. Each source must hold
#             every object of its pinned commit: a full clone, or a full-content fetch at the pin (README.md here).
#             The partial (--filter=blob:none) clones tools/refresh_repos.py makes are refused.
#
# Every checkout is verified (pinned HEAD on its branch, all objects present, clean worktree); any gap exits 1.
# Then: MUDMAPS_REPOS_ROOT=OUT dotnet test MudMaps.slnx -c Release
set -euo pipefail
OUT="${1:?usage: build-frozen-root.sh OUT [SOURCE]}"
SRC="${2:-/mnt/mudmaps/InternalRepos}"
PINS="$(cd "$(dirname "$0")" && pwd)/pins.txt"
mkdir -p "$OUT"
if [ -n "$(ls -A "$OUT")" ]; then echo "OUT must be new or empty: $OUT" >&2; exit 1; fi
while read -r repo commit branch; do
  [ -z "$repo" ] && continue
  case "$repo" in */*) ;; *) echo "bad repository name: $repo" >&2; exit 1 ;; esac
  case "$commit" in *[!0-9a-f]*|"") echo "bad commit for $repo" >&2; exit 1 ;; esac
  [ ${#commit} -eq 40 ] || { echo "bad commit for $repo" >&2; exit 1; }
  git -C "$SRC/$repo" cat-file -e "$commit^{commit}" || { echo "$repo: $commit is not in $SRC/$repo" >&2; exit 1; }
  # Older git records a partial clone as extensions.partialClone, current git as remote.<name>.promisor.
  if [ -n "$(git -C "$SRC/$repo" config --get-regexp '^(extensions\.partialclone|remote\..*\.promisor)$' \
         | awk '$1 ~ /partialclone/ || tolower($2) ~ /^(true|yes|on|1)$/' || true)" ]; then
    echo "$repo: $SRC/$repo is a partial clone (blobs left on the server); fetch the pin with full content instead" \
         "(tools/frozen-repos/README.md)" >&2
    exit 1
  fi
  mkdir -p "$OUT/$(dirname "$repo")"
  # --local copies (or hard-links) the objects: the frozen tree does not depend on the source keeping them later.
  git clone --quiet --local --no-checkout -- "$SRC/$repo" "$OUT/$repo"
  # A loose branch ref at the pinned commit: the readers take the head from .git/HEAD and refs/heads/<branch>.
  git -C "$OUT/$repo" checkout --quiet -B "$branch" "$commit"
  [ "$(git -C "$OUT/$repo" rev-parse HEAD)" = "$commit" ] || { echo "$repo: checkout did not land on $commit" >&2; exit 1; }
  # The right HEAD is not proof of a whole tree: git checkout reports missing blobs and still exits 0.
  git -C "$OUT/$repo" fsck --connectivity-only --no-dangling --no-progress >/dev/null 2>&1 \
    || { echo "$repo: incomplete checkout at $commit (objects missing in $SRC/$repo)" >&2; exit 1; }
  [ -z "$(git -C "$OUT/$repo" status --porcelain 2>&1)" ] \
    || { echo "$repo: incomplete checkout at $commit (worktree differs from the commit)" >&2; exit 1; }
  echo "$repo $commit $branch"
done < "$PINS"
