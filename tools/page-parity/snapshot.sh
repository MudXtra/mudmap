#!/usr/bin/env bash
# page-parity snapshot: copy what the pages read (each repository's graph and licence file, and the merged graph)
# from a checkout of the mapped repositories to a fresh directory, then make it read-only. Both images read this copy,
# so the data cannot move between the two runs.
#   tools/page-parity/snapshot.sh <repos dir> <dest dir> <owner/repo>...
set -euo pipefail
src=$1 dest=$2
shift 2
mkdir -p "$dest/_merged/mud"
cp "$src/_merged/mud/graph.json" "$dest/_merged/mud/"
for repo in "$@"; do
  mkdir -p "$dest/$repo/graphify-out"
  cp "$src/$repo/graphify-out/graph.json" "$dest/$repo/graphify-out/"
  for f in "$src/$repo"/LICEN[CS]E*; do [ -f "$f" ] && cp "$f" "$dest/$repo/"; done
done
chmod -R a+rX,a-w "$dest"
find "$dest" -type f | wc -l
