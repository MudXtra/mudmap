#!/usr/bin/env bash
# Publish the table generator (DESIGN-r2 §15.2/§16.2/§16.4, §12.1). Runs ONLY under tools/build-entry.sh, which the
# entry sequence in tools/tablegen/README.md starts; calling this file from a checkout is refused.
#
#   build    the guard, one locked restore, one --no-restore publish with a binlog, into scratch only
#   package  the staged result <scratch>/stage = generator-<commit>.d/{gen/,gen.sha256,PROVENANCE,BUILD_ENV}
# build-entry.sh runs the import detector between the two phases and publishes the stage with commit_publish.py.
set -euo pipefail
die() { echo "tablegen/publish: refused: $*" >&2; exit 1; }

phase=${1:-}
[[ $phase == build || $phase == package ]] || die "run only by tools/build-entry.sh through the entry sequence (tools/tablegen/README.md)"
shift
export_dir= scratch= commit= dotnet_root= sdk=
while (( $# )); do
  case $1 in
    --entry-export) export_dir=$2; shift 2 ;;
    --entry-scratch) scratch=$2; shift 2 ;;
    --entry-commit) commit=$2; shift 2 ;;
    --entry-dotnet-root) dotnet_root=$2; shift 2 ;;
    --entry-sdk) sdk=$2; shift 2 ;;
    *) die "unknown argument: $1" ;;
  esac
done
# The marker: the entry's arguments name a read-only export inside the entry's scratch, with its global.json above it.
[[ -n "$export_dir" && "$export_dir" == "$scratch/src" && "$PWD" == "$export_dir" && -f "$scratch/global.json" ]] \
  || die "run only by tools/build-entry.sh through the entry sequence (tools/tablegen/README.md)"
[[ "$commit" =~ ^[0-9a-f]{40}$ && -n "$dotnet_root" && -n "$sdk" ]] || die "missing entry arguments"
[[ -z "$(find "$export_dir" -perm /0222 -print -quit)" ]] || die "the export is not read-only"

proj=src/MudMaps.TableGen/MudMaps.TableGen.csproj
art=$scratch/build/artifacts/MudMaps.TableGen
# The same global properties for the restore and the publish (§16.4). Obj and bin go to scratch through ArtifactsPath
# (per project, so the referenced projects do not share one obj); Directory.* files are never searched for above the
# export.
props=(-p:Configuration=Release -r linux-x64 -p:SelfContained=true --artifacts-path "$art"
       -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false -p:ImportDirectoryPackagesProps=false)

if [[ $phase == build ]]; then
  python3 -I tools/tablegen/table_version.py check --export | tee "$scratch/build/table-version.out"
  dotnet restore "$proj" --locked-mode --configfile "$export_dir/nuget.config" "${props[@]}" \
    -bl:"$scratch/logs/restore-MudMaps.TableGen.binlog" -nologo -v q
  echo "restore MudMaps.TableGen $scratch/logs/restore-MudMaps.TableGen.binlog" >> "$scratch/binlogs"
  dotnet publish "$proj" --no-restore "${props[@]}" --self-contained -o "$scratch/build/MudMaps.TableGen" -m:1 \
    -bl:"$scratch/logs/publish-MudMaps.TableGen.binlog" -nologo -v q
  echo "publish MudMaps.TableGen $scratch/logs/publish-MudMaps.TableGen.binlog" >> "$scratch/binlogs"
  exit 0
fi

# ---- package ------------------------------------------------------------------------------------------------------------
identity=$(python3 -I tools/tablegen/table_version.py print)
[[ "$identity" =~ ^1/v[1-9][0-9]*$ ]] || die "no table identity"
code=$(sed -n 's/^table-version: v[0-9]* code \([0-9a-f]\{64\}\)$/\1/p' "$scratch/build/table-version.out")
[[ "$code" =~ ^[0-9a-f]{64}$ ]] || die "no covered hash from the guard"
built=$scratch/build/MudMaps.TableGen
gen=$scratch/stage/gen
cp -R "$built" "$gen"
chmod -R u+w "$gen"
# The AssemblyMetadata("MudMaps.TableVersion", "<N>") blob: two length-prefixed UTF-8 strings, key then value.
python3 -I -c 'import sys; k=b"MudMaps.TableVersion"; v=sys.argv[2].encode(); d=open(sys.argv[1],"rb").read(); sys.exit(0 if bytes([len(k)])+k+bytes([len(v)])+v in d else 1)' \
  "$gen/MudMaps.Tables.dll" "${identity#1/v}" || die "MudMaps.Tables.dll does not carry the table version metadata ${identity#1/v} ($identity)"
[[ -f "$gen/MudMaps.TableGen" && -x "$gen/MudMaps.TableGen" ]] || die "no generator executable"
# The generator's runtime identity, read the way its writer reads it, must equal the pin's final record (cross-review
# cross-review bug 1: a byte search can find the right value in a build that runs with another).
gen_check=$(timeout --kill-after=10 60 "$gen/MudMaps.TableGen" --check-identity) || die "the generator's --check-identity failed"
[[ "$gen_check" == "identity $identity"$'\n'"folder t${identity/\//-}" ]] \
  || die "the generator reports '${gen_check//$'\n'/; }', the pin $identity"
echo "$gen_check" > "$scratch/build/generator-identity.out"
[[ -z "$(find "$gen" ! -type f ! -type d -print -quit)" ]] || die "a link or special file in the publish output"
if find "$gen" -type f -printf '%P\n' | grep -vqE '^[A-Za-z0-9._+-]+(/[A-Za-z0-9._+-]+)*$'; then
  die "a file name the driver does not accept"
fi
(cd "$gen" && find . -type f ! -name SHA256SUMS -printf '%P\n' | LC_ALL=C sort | xargs -d '\n' sha256sum > SHA256SUMS)
sha256sum "$gen/SHA256SUMS" | cut -d' ' -f1 > "$scratch/stage/gen.sha256"

runtime=$(grep -o '"runtimepack.Microsoft.NETCore.App.Runtime.linux-x64/[0-9.]*' "$gen/MudMaps.TableGen.deps.json" | head -1 | sed 's#.*/##')
[[ "$runtime" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || die "no runtime pack version in deps.json"
locks=$(cd "$export_dir" && sha256sum src/MudMaps.Tables/packages.lock.json src/MudMaps.TableGen/packages.lock.json)
sdk_actual=$(dotnet --version)
[[ "$sdk_actual" == "$sdk" ]] || die "SDK changed during the build"
{
  echo "commit $commit"
  echo "table-identity $identity"
  echo "covered-hash $code"
  echo "sdk $sdk_actual"
  echo "runtime-pack Microsoft.NETCore.App.Runtime.linux-x64 $runtime"
  while read -r h p; do echo "lock-sha256 $p $h"; done <<<"$locks"
  echo "generator-sha256 $(cat "$scratch/stage/gen.sha256")"
} > "$scratch/stage/PROVENANCE"
{
  echo "commit $commit"
  echo "sdk $sdk_actual"
  echo "runtime-pack Microsoft.NETCore.App.Runtime.linux-x64 $runtime"
  echo "dotnet-root $dotnet_root"
  cat "$scratch/host-env"
} > "$scratch/stage/BUILD_ENV"
echo "generator-$commit.d" > "$scratch/final-name"
echo "tablegen/publish: staged generator-$commit.d ($(wc -l < "$gen/SHA256SUMS") files, $identity)"
echo "  unit: --generator <OUT>/generator-$commit.d/gen --generator-sha256 $(cat "$scratch/stage/gen.sha256")"
