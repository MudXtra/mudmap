# Rebuilding Mud Maps from nothing

Use this when every server, disk and copy is gone and all you have is this repository and the owner's secrets. Work
top to bottom. Each step says what to run and what you should see. If a step does not print what it says, stop there.

The examples use the reference layout `/mnt/mudmaps/...` on the build host, the same paths the unit files and tests
use. Another layout works, but then you must change the same paths in the unit files and in `driver.py`'s two path
constants before you publish (see [tools/tablegen/README.md](../tools/tablegen/README.md), "Install").

## What you must have

| Thing | Version or pin | Where it comes from |
|---|---|---|
| This repository | the commit you deploy (`main`) | GitHub, `MudXtra/mudmap` |
| The 15 mapped repositories | their default branches (maps, lookups) and their latest releases (tables) | GitHub; the list is `src/MudMaps.Server/MapsOptions.cs` and `tools/refresh_repos.py` |
| .NET SDK | exactly `10.0.116`, at a fixed dotnet root | `deploy/build-toolchain.txt` (`dotnet-root`, `sdk-version`) |
| graphify, for the maps | `graphifyy` 0.9.124 | `uv tool install graphifyy==0.9.124` |
| graphify, inside the image | `graphifyy[mcp]` 0.9.108, hash-locked | `deploy/graphify/requirements.in` and `requirements.lock`; the image installs it |
| Python | 3.11 or newer on the build host (3.12.13 inside the image) | your distribution |
| Docker with the compose plugin | any current release | your distribution |
| Base images | pinned by digest | `deploy/Dockerfile` |
| A Linux build host with systemd user units | for the nightly tables | |
| A production host with Docker | can be the build host | |
| A TLS reverse proxy and a DNS name | your choice | |

Secrets, by name only (the values are with the owner, never in this repository):

| Secret | Used as | Without it |
|---|---|---|
| `github-token` | a GitHub token with public, read-only access, in the file `<stack>/secrets/github-token`, read by `Maps__GitHubTokenFile` | the site runs, but shows no live pull requests and the PR tools answer without live data |

Nothing else is secret. The image needs no registry login (its bases are public), and the MCP server has no sign-in.

## The steps

### 1. Get the repository and check its pin

```bash
git clone https://github.com/MudXtra/mudmap.git /mnt/mudmaps/repos/mud-maps
cd /mnt/mudmaps/repos/mud-maps
python3 -I tools/tablegen/table_version.py check; echo "exit $?"
python3 -I tools/tablegen/table_version.py print
```

Expect `exit 0` and `1/v3`. `1/v3` is the table identity the server will look for (`<table root>/t1-v3`).

### 2. Build and test

```bash
export PATH=/usr/lib/dotnet:$PATH          # the dotnet-root in deploy/build-toolchain.txt
dotnet --version                           # 10.0.116
dotnet build MudMaps.slnx -c Release
dotnet test MudMaps.slnx -c Release --no-build --filter "Category!=InternalRepos"
tools/frozen-repos/build-frozen-root.sh /mnt/mudmaps/frozen-repos     # once; the clones the full suite compares with
MUDMAPS_REPOS_ROOT=/mnt/mudmaps/frozen-repos tools/test.sh
git checkout -- src/MudMaps.City/packages.lock.json src/MudMaps.Stars/packages.lock.json
```

Expect `0 Error(s)` from the build, two `Passed!` lines (`MudMaps.Shared.Tests`, `MudMaps.Server.Tests`) with
`Failed: 0`, and `test.sh: exit 0` (some Python tests skip on a host without the reference layout; that is expected).
The last line undoes the lock-file rewrite a local build makes; the image build needs the committed lock files.

### 3. Clone and map the repositories

```bash
python3 tools/refresh_repos.py --root /mnt/mudmaps/InternalRepos --dry-run    # what it will do
python3 tools/refresh_repos.py --root /mnt/mudmaps/InternalRepos
```

Expect a JSON report at the end with `"ok"` for all 15 repositories and `"merge": "ok"`, exit 0. You now have
`/mnt/mudmaps/InternalRepos/<owner>/<repo>/graphify-out/graph.json` for each repository and
`/mnt/mudmaps/InternalRepos/_merged/mud/graph.json`. The first run takes a while (MudBlazor is the largest).

### 4. Publish the table generator

Run the build entry from [deploy/README.md](../deploy/README.md) ("The build entry") with
`MM_REPO=/mnt/mudmaps/repos/mud-maps`, `MM_COMMIT=<the full 40-character commit>`, `MM_MODE=publish-generator` and
`MM_OUT=/mnt/mudmaps/tools/mudmaps-tablegen` (an existing folder). Paste the sequence exactly; change only those
four values.

Expect exit 0 and a new folder `/mnt/mudmaps/tools/mudmaps-tablegen/generator-<commit>.d/` holding `gen/`,
`gen.sha256`, `PROVENANCE` and `BUILD_ENV`.

### 5. Build the lookup index

```bash
G=/mnt/mudmaps/tools/mudmaps-tablegen/generator-<commit>.d/gen/MudMaps.TableGen
python3 tools/refresh_repos.py --root /mnt/mudmaps/InternalRepos \
  --generator "$G" --lookup /mnt/mudmaps/state/mudmaps-lookup
```

Expect `"lookup": "ok"` in the report and about 30 shard files in `/mnt/mudmaps/state/mudmaps-lookup`.

Then put this command on an hourly timer (a systemd user timer works), so the maps and lookups follow the
repositories. The server notices new graphs by itself.

### 6. The table root and the nightly tables

Follow [deploy/DEPLOY-CHECKLIST.md](../deploy/DEPLOY-CHECKLIST.md), section D ("First install of the table root"),
with `<root>` = `/mnt/mudmaps/state/mudmaps-tables`, then [tools/tablegen/README.md](../tools/tablegen/README.md),
"Install": copy `driver.py` beside the generator, fill in `--generator`, `--generator-sha256` and the driver's sha256 in
`mudmaps-tablegen.service`, install the unit and timer as user units, run the Q6 preflight (checklist section F),
then enable the timer. To have tables tonight rather than tomorrow, start the service once by hand:

```bash
systemctl --user start mudmaps-tablegen.service
systemctl --user show -p ExecMainStatus mudmaps-tablegen.service
```

Expect `ExecMainStatus=0` (or `10`: indexed, a few libraries left for the next night), and
`/mnt/mudmaps/state/mudmaps-tables/t1-v3/index.json` with `"build": "1/v3"` and one `<owner>.<repo>.api.json` per
library plus one `@<version>` file per release.

### 7. Build the image

Run the same build entry with `MM_MODE=build-image` and `MM_OUT=<an existing artifacts folder>`.

Expect exit 0 and `<artifacts>/<commit12>-g0.9.108/` holding `IMAGE_ID`, `COMMIT`, `SHA256SUMS`, `TABLES_IDENTITY`
(`1/v3`), `BUILD_ENV`, `FILES.sha256`, the logs and the image tar. `docker image ls mudmaps` shows
`mudmaps:<commit12>-g0.9.108` with the ID in `IMAGE_ID`.

On another production host: copy the tar over, check it against `SHA256SUMS`, and `docker load -i <tar>`.

### 8. The production host

```bash
S=/srv/stacks/mudmaps                      # any folder
mkdir -p $S/state $S/secrets
sudo chown 1654:1654 $S/state
install -m 0400 /dev/stdin $S/secrets/github-token   # paste the token, then Ctrl-D
cp deploy/compose.yaml $S/compose.yaml
sed -i "s/__TAG__/<commit12>-g0.9.108/" $S/compose.yaml
```

Write `$S/.env` (see [DEPLOY.md](DEPLOY.md) for every name):

```bash
MUDMAPS_STACK_DIR=/srv/stacks/mudmaps
MUDMAPS_REPOS_DIR=<read-only view of /mnt/mudmaps/InternalRepos>
MUDMAPS_LOOKUP_DIR=<read-only view of /mnt/mudmaps/state/mudmaps-lookup>
MUDMAPS_TABLES_DIR=<read-only view of /mnt/mudmaps/state/mudmaps-tables>
MUDMAPS_BIND_ADDR=<the address your reverse proxy reaches>
MUDMAPS_FRAME_ANCESTOR=                    # empty unless another site frames this one
```

If the production host is not the build host, the three data folders reach it as read-only mounts (a network share or
a bind mount into a container host). The container must be able to read them as "other".

The secret file must be readable by the container user (`1654`): Docker Compose file secrets are bind mounts, so set
its owner or mode to allow that.

### 9. Check the tables, then start

```bash
deploy/preflight-tables.sh --image "$(cat <artifacts>/<commit12>-g0.9.108/IMAGE_ID)" \
  --recorded-id <artifacts>/<commit12>-g0.9.108/IMAGE_ID --tables <MUDMAPS_TABLES_DIR>
echo "exit $?"
docker compose -p mudmaps -f $S/compose.yaml up -d
```

Expect a line `preflight-tables: <image> reads 1/v3 as 1654:1654 from <root> ...` and `exit 0`, then a running
container `mudmaps`.

### 10. The front door

Point your reverse proxy (TLS) at `MUDMAPS_BIND_ADDR:8840`, and the DNS name at the proxy. The app sets its own
security headers (CSP included); the proxy only forwards.

## How do I know it worked

On the public name (or `http://<MUDMAPS_BIND_ADDR>:8840` before the proxy is up):

- [ ] `curl -s <site>/api/health` shows `"ready":true`, `areas` above 100, `"prsLive":true`, a `tokenExpiresAt` date,
      `"research":"ready"`, `"components":"ready"` and `"componentsStale":0`.
- [ ] `<site>/space/` and `<site>/city/` show the maps with all 15 repositories.
- [ ] `<site>/space/connect` shows the MCP address and, when `Maps__Skills__Enabled` is on, the three skills.
- [ ] `curl -s <site>/api/v1/tools` lists 12 tools.
- [ ] `curl -s <site>/skills/index.json` lists the versions in `skills/published.json` (only with skills on).
- [ ] `systemctl --user list-timers` on the build host shows the nightly table timer and your hourly refresh timer.
- [ ] The next morning, `t1-v3/index.json` has a new `generatedAt`.

## What this repository cannot bring back

| Lost thing | What it means | Where it is kept |
|---|---|---|
| The public visit and call counters (`Usage__StateFile`, `stats.json`) | the figures on the site start again from zero | only in the production stack's `state/` folder; back it up yourself |
| The GitHub token | no live pull requests until a new one is made | with the owner |
| The production compose copy and `.env` | rebuilt from `deploy/compose.yaml` and step 8 | on the production host |
| Reverse proxy, TLS, DNS | rebuilt by hand (step 10) | with the owner |
| Old images (rollback targets) | a rebuild of the same commit gives a new image with a new ID; there is nothing older to roll back to | on the production host |
| Old table sets | the tables are rebuilt from the libraries' releases; a release removed from NuGet or GitHub since cannot be read again | the table root on the build host |
