#!/usr/bin/env bash
# Build the deploy image (DESIGN-r2 §15.2/§16.2/§16.4, §12.1). Runs ONLY under tools/build-entry.sh, which the entry
# sequence in deploy/README.md starts; calling this file from a checkout is refused.
#
#   build    the guard, then for MudMaps.City, MudMaps.Stars and MudMaps.Server: one locked restore and one --no-restore
#            publish each, with binlogs, into scratch only
#   package  (after the import detector passed) the docker context in scratch, docker build, the image's own
#            --check-identity (by ID, --network none) compared with the pin, docker save, and the staged artifact folder
#            <sha12>-g0.9.108/: the tar, IMAGE_ID, COMMIT, SHA256SUMS, TABLES_IDENTITY, BUILD_ENV, logs
# build-entry.sh publishes the stage with commit_publish.py. Never pushes; the tar is shipped by the deploy step.
set -euo pipefail
die() { echo "deploy/build-image: refused: $*" >&2; exit 1; }

phase=${1:-}
[[ $phase == build || $phase == package ]] || die "run only by tools/build-entry.sh through the entry sequence (deploy/README.md)"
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
[[ -n "$export_dir" && "$export_dir" == "$scratch/src" && "$PWD" == "$export_dir" && -f "$scratch/global.json" ]] \
  || die "run only by tools/build-entry.sh through the entry sequence (deploy/README.md)"
[[ "$commit" =~ ^[0-9a-f]{40}$ && -n "$dotnet_root" && -n "$sdk" ]] || die "missing entry arguments"
[[ -z "$(find "$export_dir" -perm /0222 -print -quit)" ]] || die "the export is not read-only"

version=0.9.108
sha12=${commit:0:12}
name="$sha12-g$version"
tag="mudmaps:$name"

# The same global properties for each restore and its publish (§16.4); obj/bin per top project in scratch.
props() {
  local top=$1
  echo -p:Configuration=Release --artifacts-path "$scratch/build/artifacts/$top" \
    -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false -p:ImportDirectoryPackagesProps=false
  [[ $top != MudMaps.Server ]] || echo -r linux-x64 -p:SelfContained=true
}

if [[ $phase == build ]]; then
  python3 -I tools/tablegen/table_version.py check --export | tee "$scratch/build/table-version.out"
  for top in MudMaps.City MudMaps.Stars MudMaps.Server; do
    proj=src/$top/$top.csproj
    read -r -a p <<<"$(props "$top" | tr '\n' ' ')"
    dotnet restore "$proj" --locked-mode --configfile "$export_dir/nuget.config" "${p[@]}" \
      -bl:"$scratch/logs/restore-$top.binlog" -nologo -v q
    echo "restore $top $scratch/logs/restore-$top.binlog" >> "$scratch/binlogs"
    extra=()
    [[ $top != MudMaps.Server ]] || extra=(--self-contained)
    dotnet publish "$proj" --no-restore "${p[@]}" "${extra[@]}" -o "$scratch/build/$top" -m:1 \
      -bl:"$scratch/logs/publish-$top.binlog" -nologo -v q
    echo "publish $top $scratch/logs/publish-$top.binlog" >> "$scratch/binlogs"
  done
  exit 0
fi

# ---- package (after the detector) ---------------------------------------------------------------------------------------
identity=$(python3 -I tools/tablegen/table_version.py print)
[[ "$identity" =~ ^1/v[1-9][0-9]*$ ]] || die "no table identity"
code=$(sed -n 's/^table-version: v[0-9]* code \([0-9a-f]\{64\}\)$/\1/p' "$scratch/build/table-version.out")
[[ "$code" =~ ^[0-9a-f]{64}$ ]] || die "no covered hash from the guard"
ctx=$scratch/build/context
mkdir -p "$ctx/site" "$ctx/graphify"
# The map apps by segment (the Stars app is served as "space"), with the base href the server's path base expects.
for pair in City:city Stars:space; do
  app=${pair%%:*} segment=${pair##*:}
  cp -R "$scratch/build/MudMaps.$app/wwwroot" "$ctx/site/$segment"
  chmod -R u+w "$ctx/site/$segment"
  sed -i "s#<base href=\"/\" />#<base href=\"/$segment/\" />#" "$ctx/site/$segment/index.html"
  rm -f "$ctx/site/$segment/index.html.gz" "$ctx/site/$segment/index.html.br"
  grep -q "<base href=\"/$segment/\" />" "$ctx/site/$segment/index.html" || die "no base href in $segment/index.html"
done
cp -R "$scratch/build/MudMaps.Server" "$ctx/server"
chmod -R u+w "$ctx/server"
runtime=$(grep -o '"runtimepack.Microsoft.AspNetCore.App.Runtime.linux-x64/[0-9.]*' "$ctx/server/MudMaps.Server.deps.json" | head -1 | sed 's#.*/##')
IFS=. read -r ma mi pa <<<"${runtime:-0.0.0}"
if [[ ! "$ma.$mi.$pa" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || (( ma < 10 || (ma == 10 && mi == 0 && pa < 15) )); then
  die "server runtime ${runtime:-unknown} below 10.0.15"
fi
cp deploy/graphify/run.py deploy/graphify/requirements.lock "$ctx/graphify/"
cp deploy/Dockerfile "$ctx/Dockerfile"
chmod -R u+w "$ctx"

stage=$scratch/stage
mkdir -p "$stage/logs"
docker build -t "$tag" -f "$ctx/Dockerfile" "$ctx" > "$stage/logs/docker-build.log" 2>&1 || { tail -40 "$stage/logs/docker-build.log" >&2; die "docker build failed"; }
docker save "$tag" | zstd -q -T0 -19 -o "$stage/mudmaps-$name.tar.zst"
docker image inspect --format '{{.Id}}' "$tag" > "$stage/IMAGE_ID"
grep -qE '^sha256:[0-9a-f]{64}$' "$stage/IMAGE_ID" || die "no image id"
# The built image's own reader states its identity (§2.3, §4 must 4); it must equal the pin's. By ID, no network.
image_id=$(cat "$stage/IMAGE_ID")
timeout --kill-after=10 120 docker run --rm --read-only --network none "$image_id" --check-identity > "$stage/logs/check-identity.log" 2>&1 \
  || { cat "$stage/logs/check-identity.log" >&2; die "the image's --check-identity failed"; }
image_identity=$(sed -n 's/^identity \(.*\)$/\1/p' "$stage/logs/check-identity.log" | head -1)
[[ "$image_identity" == "$identity" ]] || die "the image reports identity '$image_identity', the pin $identity"
(cd "$stage" && sha256sum "mudmaps-$name.tar.zst" > SHA256SUMS)
echo "$commit" > "$stage/COMMIT"
echo "$identity" > "$stage/TABLES_IDENTITY"
locks=$(cd "$export_dir" && sha256sum src/*/packages.lock.json)
sdk_actual=$(dotnet --version)
[[ "$sdk_actual" == "$sdk" ]] || die "SDK changed during the build"
{
  echo "commit $commit"
  echo "table-identity $identity"
  echo "covered-hash $code"
  echo "sdk $sdk_actual"
  echo "runtime-pack Microsoft.AspNetCore.App.Runtime.linux-x64 $runtime"
  while read -r h p; do echo "lock-sha256 $p $h"; done <<<"$locks"
  echo "dotnet-root $dotnet_root"
  cat "$scratch/host-env"
  echo "docker: $(docker version --format '{{.Server.Version}}')"
} > "$stage/BUILD_ENV"
cp "$scratch/build/table-version.out" "$stage/logs/table-version.log"
echo "$name" > "$scratch/final-name"
echo "deploy/build-image: staged $name ($tag, $(cat "$stage/IMAGE_ID"))"
