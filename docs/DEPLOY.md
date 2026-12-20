# Deploying Mud Maps

This is the general deploy. The table-specific steps for every swap (preflight, format version changes, rollback) are
in [deploy/DEPLOY-CHECKLIST.md](../deploy/DEPLOY-CHECKLIST.md); a full rebuild from nothing is in
[REBUILD.md](REBUILD.md).

## What runs where

| Piece | Runs on | Writes | Reads |
|---|---|---|---|
| `tools/refresh_repos.py` (hourly timer) | build host | repository clones, graphs, merged graph, lookup index | GitHub |
| `mudmaps-tablegen` unit (nightly timer) | build host | `<table root>/t1-v<N>/` | the libraries' releases |
| `mudmaps` container | production host (may be the build host) | only `Usage__StateFile` | the three data folders, read-only; GitHub with the token |
| Reverse proxy | your choice | | forwards HTTPS to the container's published port |

## 1. Build the image

Only through the build entry in [deploy/README.md](../deploy/README.md), with `MM_MODE=build-image`. It builds one
commit from its git objects (never a working copy), with the SDK in `deploy/build-toolchain.txt` and locked packages,
and writes `<out>/<commit12>-g0.9.108/` with the image tar, `IMAGE_ID`, `COMMIT`, `SHA256SUMS` and the logs. The
image is tagged `mudmaps:<commit12>-g0.9.108` (`g0.9.108` is the graphify version inside).

Record `IMAGE_ID` and the tar's sha256 where your deploy notes live; every later check compares against them.

## 2. Host configuration: `.env`

`deploy/compose.yaml` takes every host value from a `.env` file beside it. All but the last are required; a missing
one stops `docker compose` with "set in .env".

| Name | What |
|---|---|
| `MUDMAPS_STACK_DIR` | Stack folder: `state/` (writable by uid `1654`) and `secrets/github-token` |
| `MUDMAPS_REPOS_DIR` | Read-only: the repository clones and `_merged/mud/graph.json` |
| `MUDMAPS_LOOKUP_DIR` | Read-only: the lookup index |
| `MUDMAPS_TABLES_DIR` | Read-only: the table root (the server adds `t1-v<N>`) |
| `MUDMAPS_BIND_ADDR` | Host address the container's port `8840` is published on |
| `MUDMAPS_FRAME_ANCESTOR` | Optional https origin allowed to frame the site; empty means the site only |

The compose file switches on research, the component tables and the lookup index. It never switches on
`/skills`: publishing a skill version is a deliberate step, so set `Maps__Skills__Enabled: "true"` in the
host's own copy of the compose file once the versions in `skills/published.json` are approved.

## 3. Swap

1. Load the image if it was built elsewhere: check the tar against `SHA256SUMS`, then `docker load -i <tar>`, and
   check `docker image inspect --format '{{.Id}}' <tag>` against `IMAGE_ID`.
2. Keep the current compose file as a dated copy beside it, then change the `image:` line (a tag, or the image ID to
   pin it exactly).
3. Run the table preflight (`deploy/preflight-tables.sh`, checklist section A) within a few minutes of the swap.
4. `docker compose -p mudmaps -f <stack>/compose.yaml up -d`.
5. Check: `curl -s http://<bind addr>:8840/api/health` until `"ready":true`; `research` and `components` `ready`;
   `componentsStale` 0; then the public name.

## 4. Roll back

Keep the previous image loaded and the previous compose copy. Rolling back is step 3 again with the old compose
file: preflight the old image against its own table folder (each image reads only its own `t1-v<N>`), then `up -d`.
After a format version change, read checklist section C before removing anything old.

## 5. Day to day

- Health: `/api/health` (map, pull requests, token expiry, research, components) and `/api/status` (lookup index).
- Logs: `docker logs mudmaps` (json-file, 3 × 10 MB kept).
- The token expiry shows in `/api/health` as `tokenExpiresAt`; renew the token before then and replace the secret
  file, then recreate the container.
- Off switches without a rebuild: see the README, "Operate".
