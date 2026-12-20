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

Record `IMAGE_ID` and the `.tar.zst` sha256 where your deploy notes live, off the build host; every later check
compares against them.

## 2. Host configuration: `.env`

`deploy/compose.yaml` takes every host value from a `.env` file. All but the last are required; a missing one stops
`docker compose` with "set in .env". Name the file explicitly in every command (`--env-file "<stack>/.env"`), so
Compose never picks up a `.env` from the folder you happen to be in. Replace every `<…>` below before you paste.

| Name | What |
|---|---|
| `MUDMAPS_STACK_DIR` | Stack folder: `state/` (writable by uid `1654`) and `secrets/github-token` (readable by uid `1654`; may be empty, see [REBUILD.md](REBUILD.md) step 8) |
| `MUDMAPS_REPOS_DIR` | Read-only: the repository clones and `_merged/mud/graph.json` |
| `MUDMAPS_LOOKUP_DIR` | Read-only: the lookup index |
| `MUDMAPS_TABLES_DIR` | Read-only: the table root (the server adds `t1-v<N>`) |
| `MUDMAPS_BIND_ADDR` | Host address the container's port `8840` is published on |
| `MUDMAPS_FRAME_ANCESTOR` | Optional https origin allowed to frame the site; empty means the site only |

The compose file switches on research, the component tables and the lookup index. It never switches on
`/skills`: publishing a skill version is a deliberate step, so set `Maps__Skills__Enabled: "true"` in the
host's own copy of the compose file once the versions in `skills/published.json` are approved.

## 3. Swap

1. Load the image if it was built elsewhere: in the copied `<commit12>-g0.9.108/` folder run `sha256sum -c SHA256SUMS`
   and compare the sum with your record, then `zstd -d mudmaps-<commit12>-g0.9.108.tar.zst` and
   `docker load -i mudmaps-<commit12>-g0.9.108.tar`, and check
   `docker image inspect --format '{{.Id}}' mudmaps:<commit12>-g0.9.108` against the `IMAGE_ID` in your record.
2. Keep the current compose file as a dated copy beside it, then change the `image:` line (a tag, or the image ID to
   pin it exactly).
3. Run the table preflight (`deploy/preflight-tables.sh`, checklist section A) within a few minutes of the swap, and
   the frame-header check before `up -d` (checklist section E).
4. `docker compose -p mudmaps --env-file "<stack>/.env" -f "<stack>/compose.yaml" up -d`.
5. Check: `curl -s http://<bind addr>:8840/api/health` until `"ready":true`; `research` and `components` `ready`;
   `componentsStale` 0; the frame-header check after `up -d` (section E); then the public name.

## Upgrading a host that runs an older compose file

A host set up from an older `deploy/compose.yaml` (for example the one on GitHub before the component tables) needs
more than a new `image:` line. Compare the host's copy with the new file and carry these over by hand:

- **Two new read-only mounts:** `MUDMAPS_TABLES_DIR` (the table root, with `t1-v<N>` in it) and `MUDMAPS_LOOKUP_DIR`
  (the lookup index). Build them first ([REBUILD.md](REBUILD.md) steps 5 and 6); the new file will not start without
  them.
- **The frame origin.** The old file had the embedding origins written into it; the new one reads one origin from
  `MUDMAPS_FRAME_ANCESTOR`, and empty means the site only. Put the origin you approved before into `.env` (a second
  one goes in the host's compose copy as `Maps__FrameAncestors__1`), never into the repository. Run checklist section
  E before and after the swap: an embedding site breaks silently if the origin is dropped.
- **Your own switches.** Anything the host turned on or off itself (for example `Maps__Skills__Enabled: "true"` for
  approved skill versions, or an off switch from the README's "Operate") is not in the new file. Copy it across.
- Keep the old compose file as a dated copy beside the new one: it is your rollback.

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
