#!/usr/bin/env bash
# Builds a frozen clone root for the test suite (item 20): every repository in pins.txt cloned from the
# local clones' own objects (no network) and checked out at its pinned commit on its branch, so OracleTests and every
# test that reads MUDMAPS_REPOS_ROOT see the same trees whatever the live clones have pulled since.
#
#   tools/frozen-repos/build-frozen-root.sh OUT [SOURCE]
#     OUT     a new or empty directory (for example /mnt/mudmaps/tmp/frozen-repos)
#     SOURCE  the live clones (default /mnt/mudmaps/InternalRepos); only read, never written
#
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
  mkdir -p "$OUT/$(dirname "$repo")"
  # --local copies (or hard-links) the objects: the frozen tree does not depend on the source keeping them later.
  git clone --quiet --local --no-checkout -- "$SRC/$repo" "$OUT/$repo"
  # A loose branch ref at the pinned commit: the readers take the head from .git/HEAD and refs/heads/<branch>.
  git -C "$OUT/$repo" checkout --quiet -B "$branch" "$commit"
  [ "$(git -C "$OUT/$repo" rev-parse HEAD)" = "$commit" ] || { echo "$repo: checkout did not land on $commit" >&2; exit 1; }
  echo "$repo $commit $branch"
done < "$PINS"
