#!/usr/bin/env bash
# The build entry (DESIGN-r2 §15.1 with §16.1, §15.2 with §16.3/§16.4, §16.2 with §17).
#
# Run ONLY by the entry sequence in tools/tablegen/README.md (the same text is in deploy/README.md). That sequence writes
# this file from the reviewed commit's blob, checks its blob id, and execs it under env -i. Never run a working copy.
#
#   entry.sh --repo <abs repo> --commit <40-hex> --mode <publish-generator|build-image|verify-published> --out <abs path>
#
# 1. Exports the commit blob by blob into a fresh scratch folder (no git archive, no attributes, no filters, replacement
#    objects off, no inherited GIT_*), checks every blob id and the exact file set, and makes the export read-only.
# 2. Runs the export's own mode script (phase "build": one locked restore, then --no-restore publishes with -bl).
# 1b. Runs the export's pin review (tools/tablegen/table_version.py review) of the commit against the repository.
# 3. Runs the advisory import detector (tools/build/imports_check.py) over every binlog; it also checks the executed
#    restore and publish command lines recorded in each binlog exactly.
# 4. Runs the mode script's phase "package" (staged result; docker build for the image), then publishes the staged result
#    through tools/build/commit_publish.py: .incoming-* inside OUT, one renameat2(RENAME_NOREPLACE), fsync(OUT). The
#    stage carries build-evidence/ (binlogs, executed argument lists, pin review).
#
# Exit codes: 0 published; 1 refused or failed, no final name; 5 published, durability uncertain (see the README).
set -euo pipefail
umask 022

# The only PATH any tool here runs with. (A test copies this file with this one line changed to put a fault-injecting
# git first; the entry sequence never does that.)
TOOL_PATH=/usr/bin:/bin

die() { echo "build-entry: refused: $*" >&2; exit 1; }

repo= commit= mode= out=
while (( $# )); do
  case $1 in
    --repo) repo=$2; shift 2 ;;
    --commit) commit=$2; shift 2 ;;
    --mode) mode=$2; shift 2 ;;
    --out) out=$2; shift 2 ;;
    *) die "unknown argument: $1" ;;
  esac
done
[[ "$commit" =~ ^[0-9a-f]{40}$ ]] || die "--commit must be a full 40-hex commit id"
# A rebuild after a failed or uncertain publication takes a new name: publish-generator:r2 publishes <name>.r2 (§17.1).
suffix=
if [[ "$mode" =~ ^(publish-generator|build-image):(r[1-9][0-9]*)$ ]]; then mode=${BASH_REMATCH[1]} suffix=.${BASH_REMATCH[2]}; fi
case $mode in publish-generator|build-image|verify-published) ;; *) die "--mode must be publish-generator, build-image (optionally :rN) or verify-published" ;; esac
# The repository: absolute, no link component, and $repo/.git a real directory (not a gitdir: file that redirects it).
[[ "$repo" == /* ]] || die "--repo must be absolute"
[[ "$(PATH=$TOOL_PATH realpath -e -- "$repo")" == "$repo" ]] || die "--repo has a link component or is not canonical"
[[ -d "$repo/.git" && ! -L "$repo/.git" ]] || die "--repo/.git must be a directory"
[[ "$(PATH=$TOOL_PATH realpath -e -- "$repo/.git")" == "$repo/.git" ]] || die "--repo/.git is a link"
# OUT: absolute, an existing directory, no link component.
[[ "$out" == /* ]] || die "--out must be absolute"
if [[ $mode == verify-published ]]; then
  [[ -d "$out" && "$(PATH=$TOOL_PATH realpath -e -- "$out")" == "$out" ]] || die "--out must name an existing published folder, no link"
else
  [[ -d "$out" && "$(PATH=$TOOL_PATH realpath -e -- "$out")" == "$out" ]] || die "--out must be an existing directory with no link component"
fi

scratch=$(PATH=$TOOL_PATH mktemp -d)
# The entry sequence's own folder (mktemp -d holding only entry.sh) is removed too.
self_dir=$(PATH=$TOOL_PATH dirname -- "$(PATH=$TOOL_PATH realpath -e -- "${BASH_SOURCE[0]}")")
cleanup() {
  PATH=$TOOL_PATH chmod -R u+w "$scratch" 2>/dev/null || true
  PATH=$TOOL_PATH rm -rf "$scratch"
  if [[ "$self_dir" =~ ^/tmp/tmp\.[A-Za-z0-9]+$ && "$(PATH=$TOOL_PATH ls -A "$self_dir" 2>/dev/null)" == entry.sh ]]; then
    PATH=$TOOL_PATH chmod u+w "$self_dir" && PATH=$TOOL_PATH rm -f "$self_dir/entry.sh" && PATH=$TOOL_PATH rmdir "$self_dir" || true
  fi
}
trap cleanup EXIT
mkdir -m 0700 "$scratch/home" "$scratch/tmp" "$scratch/nuget" "$scratch/stage" "$scratch/build" "$scratch/logs"

# Every git call: env -i with exactly these variables, and --no-replace-objects (§16.1).
G() {
  env -i PATH=$TOOL_PATH HOME="$scratch/home" LC_ALL=C GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null \
    GIT_ATTR_NOSYSTEM=1 GIT_NO_REPLACE_OBJECTS=1 git --no-replace-objects -C "$repo" "$@"
}

[[ "$(G cat-file -t "$commit")" == commit ]] || die "$commit is not a commit"

# ---- 1. the export, blob by blob (§15.1 steps 1-4) -------------------------------------------------------------------
export_dir=$scratch/src
mkdir -m 0755 "$export_dir"
G ls-tree -r -z --full-tree "$commit" > "$scratch/tree"
declare -A seen=() dirs=()
nfiles=0
while IFS= read -r -d '' rec; do
  [[ "$rec" == *$'\t'* ]] || die "malformed tree record"
  meta=${rec%%$'\t'*} path=${rec#*$'\t'}
  [[ "$meta" =~ ^([0-7]{6})\ ([a-z]+)\ ([0-9a-f]{40})$ ]] || die "malformed tree record for $path"
  m=${BASH_REMATCH[1]} t=${BASH_REMATCH[2]} id=${BASH_REMATCH[3]}
  [[ $t == blob ]] || die "tree entry is a $t, not a blob: $path"
  [[ $m == 100644 || $m == 100755 ]] || die "tree entry mode $m (link or submodule) refused: $path"
  [[ "$path" =~ ^[A-Za-z0-9._@+-]+(/[A-Za-z0-9._@+-]+)*$ ]] || die "tree path outside the name grammar: $path"
  [[ "/$path/" != */../* && "/$path/" != */./* ]] || die "tree path with a . or .. component: $path"
  [[ -z "${seen[$path]+x}" ]] || die "duplicate tree path: $path"
  seen[$path]=1
  d=$path
  while [[ "$d" == */* ]]; do d=${d%/*}; dirs[$d]=1; done
  [[ "$path" == */* ]] && mkdir -p -m 0755 "$export_dir/${path%/*}"
  [[ ! -e "$export_dir/$path" && ! -L "$export_dir/$path" ]] || die "path already present in the export: $path"
  G cat-file blob "$id" > "$export_dir/$path"
  [[ "$(G hash-object --no-filters -- "$export_dir/$path")" == "$id" ]] || die "exported blob does not hash to its id: $path"
  if [[ $m == 100755 ]]; then chmod 0555 "$export_dir/$path"; else chmod 0444 "$export_dir/$path"; fi
  nfiles=$((nfiles + 1))
done < "$scratch/tree"
(( nfiles > 0 )) || die "empty tree"
# The exact file set: only d and f entries, files equal to the tree's paths, directories equal to their parents.
{ for p in "${!seen[@]}"; do printf 'f %s\n' "$p"; done; for p in "${!dirs[@]}"; do printf 'd %s\n' "$p"; done; } \
  | LC_ALL=C sort > "$scratch/want.list"
(cd "$export_dir" && find . -mindepth 1 -printf '%y %P\n') | LC_ALL=C sort > "$scratch/have.list"
cmp -s "$scratch/want.list" "$scratch/have.list" || { diff "$scratch/want.list" "$scratch/have.list" >&2 || true; die "the export's file set differs from the commit's tree"; }
chmod -R a-w "$export_dir"
[[ -z "$(find "$export_dir" -perm /0222 -print -quit)" ]] || die "the export is not read-only"
echo "build-entry: export of $commit verified: $nfiles blobs"

if [[ $mode == verify-published ]]; then
  # Not exec: the EXIT trap removes the scratch folder afterwards.
  set +e
  env -i PATH=$TOOL_PATH LC_ALL=C bash "$export_dir/tools/build/verify-published.sh" "$out"
  exit $?
fi

# ---- 1b. the pin review of the reviewed commit (DESIGN-r2 §2.7; cross-review of 6e009bb, bug 2) ----------
# The export's own guard reads the repository's objects for the commit (git as G: no config, no replacement objects) and
# lists every covered path changed since the previous pin record took effect, with the same-format warnings. A stale pin
# or an unreadable history refuses; warnings do not, they are kept with the artifact (build-evidence/) for the reviewer.
env -i PATH=$TOOL_PATH LC_ALL=C python3 -I "$export_dir/tools/tablegen/table_version.py" review --repo "$repo" --commit "$commit" \
  > "$scratch/build/table-version-review.txt" 2>&1 || { cat "$scratch/build/table-version-review.txt" >&2; die "the pin review of $commit failed"; }
cat "$scratch/build/table-version-review.txt"

# ---- 2. the toolchain (§15.2, §16.4) ---------------------------------------------------------------------------------
tc=$export_dir/deploy/build-toolchain.txt
[[ -f "$tc" ]] || die "no deploy/build-toolchain.txt in the commit"
dotnet_root=$(sed -n 's/^dotnet-root=\(.*\)$/\1/p' "$tc") sdk=$(sed -n 's/^sdk-version=\(.*\)$/\1/p' "$tc")
[[ "$(grep -c . "$tc")" == 2 && "$dotnet_root" =~ ^/[A-Za-z0-9._/-]+$ && "$sdk" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || die "malformed build-toolchain.txt"
[[ "$(PATH=$TOOL_PATH realpath -e -- "$dotnet_root")" == "$dotnet_root" && -x "$dotnet_root/dotnet" && -d "$dotnet_root/sdk/$sdk" ]] \
  || die "the recorded SDK $sdk at $dotnet_root is not installed (or the root has a link)"
# SDK resolution searches upward from the export: this global.json above it binds exactly the recorded SDK.
printf '{"sdk":{"version":"%s","rollForward":"disable"}}\n' "$sdk" > "$scratch/global.json"

# One environment for every build step (§15.2).
B=(env -i PATH="$dotnet_root:$TOOL_PATH" HOME="$scratch/home" DOTNET_CLI_HOME="$scratch/home" NUGET_PACKAGES="$scratch/nuget"
   TMPDIR="$scratch/tmp" DOTNET_ROOT="$dotnet_root" DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 MSBUILDDISABLENODEREUSE=1
   DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1 UseSharedCompilation=false LC_ALL=C)
cd "$export_dir"
got=$("${B[@]}" dotnet --version)
[[ "$got" == "$sdk" ]] || die "dotnet --version in the export printed $got, not the recorded $sdk"

case $mode in
  publish-generator) script=tools/tablegen/publish.sh ;;
  build-image) script=deploy/build-image.sh ;;
esac
# The mode script refuses unless these entry arguments name a verified export (a marker, not a security property).
entry_args=(--entry-export "$export_dir" --entry-scratch "$scratch" --entry-commit "$commit" --entry-dotnet-root "$dotnet_root" --entry-sdk "$sdk")

# ---- 3. build, then the detector ------------------------------------------------------------------------------------
"${B[@]}" bash "$export_dir/$script" build "${entry_args[@]}"
[[ -s "$scratch/binlogs" ]] || die "the build recorded no binlog"
"${B[@]}" python3 -I "$export_dir/tools/build/imports_check.py" --export "$export_dir" --scratch "$scratch" \
  --dotnet-root "$dotnet_root" --sdk-version "$sdk" --mode "$mode" --binlogs "$scratch/binlogs" \
  || die "the import detector or the command-line check failed; nothing published"

# ---- 4. package and publish ------------------------------------------------------------------------------------------
host_env() {
  echo "git: $(env -i PATH=$TOOL_PATH git --version)"
  echo "bash: $(env -i PATH=$TOOL_PATH bash --version | head -1)"
  echo "python3: $(env -i PATH=$TOOL_PATH python3 --version)"
  echo "dotnet: $dotnet_root/dotnet $got"
}
host_env > "$scratch/host-env"
"${B[@]}" bash "$export_dir/$script" package "${entry_args[@]}"
name=$(cat "$scratch/final-name")$suffix
# The build's own evidence beside the artifact (security review of 6e009bb, should 3): every binlog, the executed
# argument lists the detector checked exactly, the pin review and the guard's output. Covered by FILES.sha256.
mkdir -m 0755 "$scratch/stage/build-evidence"
cp "$scratch/build/executed-commands.txt" "$scratch/build/table-version-review.txt" "$scratch/build/table-version.out" "$scratch/stage/build-evidence/"
while read -r kind top binlog; do cp "$binlog" "$scratch/stage/build-evidence/$kind-$top.binlog"; done < "$scratch/binlogs"
[[ ! -f "$scratch/build/generator-identity.out" ]] || cp "$scratch/build/generator-identity.out" "$scratch/stage/build-evidence/"
set +e
"${B[@]}" python3 -I "$export_dir/tools/build/commit_publish.py" publish --stage "$scratch/stage" --out "$out" --name "$name"
rc=$?
set -e
case $rc in
  0) echo "build-entry: published $out/$name" ;;
  5) echo "build-entry: published, durability uncertain: $out/$name (run verify-published; never delete or reuse the name)" >&2 ;;
  *) echo "build-entry: refused: publication failed; no final name" >&2; rc=1 ;;
esac
exit $rc
