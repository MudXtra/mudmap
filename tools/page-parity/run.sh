#!/usr/bin/env bash
# page-parity, one side: start one image on loopback over a frozen snapshot, capture, stop.
#   tools/page-parity/run.sh <image> <port> <snapshot dir> <out dir>
# The container is hardened as in deploy/compose.yaml, published on 127.0.0.1 only, gets no token or other secret
# (so it makes no GitHub call and its PR data cannot move), mounts the snapshot read-only and writes its usage
# counters to a throwaway directory inside <out dir>. It is removed when the capture ends, whatever the outcome.
# Needs NODE_PATH pointing at a directory that holds the playwright package. PARITY_FIXTURE (the PR fixture, see
# capture.mjs) is passed to the capture. PARITY_SKILLS=false leaves /skills off; the default turns it on, so the
# Components tab is captured with its download card (an image without /skills ignores the setting).
set -euo pipefail
image=$1 port=$2 snap=$3 out=$4
here=$(cd "$(dirname "$0")" && pwd)
name="mm-parity-$port"
mkdir -p "$out/state"
chmod 0777 "$out/state"
cleanup() { docker rm -f "$name" >/dev/null 2>&1 || true; }
trap cleanup EXIT
docker run -d --rm --init --name "$name" --read-only --user 1654:1654 --cap-drop ALL \
  --security-opt no-new-privileges:true --tmpfs /tmp:size=128m,mode=1777,noexec,nosuid,nodev \
  --pids-limit 256 --memory 3g --memory-swap 3g --oom-score-adj 500 \
  -e DOTNET_GCHeapHardLimit=0x30000000 -e Maps__Research__Enabled=true \
  -e Maps__Research__MergedGraph=/data/InternalRepos/_merged/mud/graph.json -e Maps__Research__MaxContexts=3 \
  -e Usage__StateFile=/var/lib/mudmaps/stats.json -e "Maps__Skills__Enabled=${PARITY_SKILLS:-true}" \
  --mount "type=bind,source=$snap,target=/data/InternalRepos,readonly" \
  --mount "type=bind,source=$out/state,target=/var/lib/mudmaps" \
  -p "127.0.0.1:$port:8080" "$image" > "$out/container.id"
for _ in $(seq 1 240); do
  if curl -fsS "http://127.0.0.1:$port/api/health" 2>/dev/null | grep -q '"research":"ready"'; then break; fi
  sleep 1
done
curl -fsS "http://127.0.0.1:$port/api/health" > "$out/health.json"
ss -ltnp 2>/dev/null | grep ":$port " > "$out/listen.txt" || true
docker inspect --format '{{.Image}} {{json .HostConfig.PortBindings}} ro={{.HostConfig.ReadonlyRootfs}} user={{.Config.User}} mem={{.HostConfig.Memory}}' "$name" > "$out/inspect.txt"
docker inspect --format '{{range .Mounts}}{{.Source}} -> {{.Destination}} rw={{.RW}}{{"\n"}}{{end}}' "$name" >> "$out/inspect.txt"
node "$here/capture.mjs" "http://127.0.0.1:$port" "$out"
docker logs "$name" > "$out/container.log" 2>&1 || true
