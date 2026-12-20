#!/usr/bin/env bash
# The repository's test run: the .NET suite and the Python suites, with the SDK logged first.
# The .NET suite needs the frozen clone root: build it once as tools/frozen-repos/README.md shows (a full-content
# fetch of each pin, then tools/frozen-repos/build-frozen-root.sh <dir> <sources>) and pass it as MUDMAPS_REPOS_ROOT=<dir>. Never point it at the live clones.
# The SDK band is the one deploy/build-toolchain.txt names (no repository global.json: it would override the build
# entry's scratch global.json, and tools/tablegen/table_version.py refuses one); a dotnet first in PATH outside that
# band fails here instead of building.
# Usage: MUDMAPS_REPOS_ROOT=<frozen root> tools/test.sh. Exit 0 when every suite passes.
set -uo pipefail
repo=$(cd "$(dirname "$0")/.." && pwd)
cd "$repo"
echo "dotnet: $(command -v dotnet)"
sdk=$(dotnet --version) || { echo "test.sh: dotnet --version failed" >&2; exit 1; }
echo "sdk: $sdk"
want=$(sed -n 's/^sdk-version=//p' deploy/build-toolchain.txt)
band() { echo "${1%.*}.$(( 10#${1##*.} / 100 ))"; }
[[ -n "$want" && "$(band "$sdk")" == "$(band "$want")" ]] || { echo "test.sh: sdk $sdk is outside the band of $want (deploy/build-toolchain.txt)" >&2; exit 1; }
[[ -n "${MUDMAPS_REPOS_ROOT:-}" ]] || { echo "test.sh: set MUDMAPS_REPOS_ROOT to the frozen clone root" >&2; exit 2; }
status=0
dotnet test MudMaps.slnx -c Release --disable-build-servers || status=1
python3 -m unittest discover -s tools/tablegen -p 'test_*.py' || status=1
python3 -m unittest discover -s tools/build -p 'test_*.py' || status=1
python3 -I tools/test_refresh_repos.py || status=1
python3 -I tools/frozen-repos/test_build_frozen_root.py || status=1
echo "test.sh: exit $status"
exit $status
