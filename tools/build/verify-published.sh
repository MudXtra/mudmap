#!/usr/bin/env bash
# Inspect a published folder after "published, durability uncertain" (exit 5) or a crash (DESIGN-r2 §17.1).
#   tools/build/verify-published.sh <OUT>/<final name>
# Run it from a verified export: the entry sequence with --mode verify-published --out <OUT>/<final name>.
# Re-verifies every file against the manifests inside the folder, then runs sync -f on OUT. Exit 0 only if both pass.
# On a failure, or an absent name: do not reuse, delete or replace the name; record it and build again under <name>.r2.
set -euo pipefail
[[ $# -eq 1 && "$1" == /* ]] || { echo "usage: $0 <OUT>/<final name> (absolute)" >&2; exit 1; }
final=${1%/}
[[ -d "$final" && ! -L "$final" ]] || { echo "verify-published: absent: $final (do not reuse the name)" >&2; exit 1; }
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
python3 -I "$here/commit_publish.py" verify "$final"
sync -f "$(dirname "$final")"
echo "verify-published: complete and synced: $final"
