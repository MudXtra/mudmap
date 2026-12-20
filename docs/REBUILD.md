# Rebuilding Mud Maps from nothing

Use this when every server, disk and copy is gone and all you have is this repository and the owner's secrets. Work
top to bottom. Each step says what to run and what you should see. If a step does not print what it says, stop there.

This is a functional rebuild from today's upstream inputs: the maps, lookups and tables are made again from the
repositories and releases as they are now, not copied bit for bit from the lost day.

Every `<…>` in a command is a value you must type in before you paste it. Commands that start with `sudo` need root;
everything else runs as the account named in the step.

The examples use the reference layout `/mnt/mudmaps/...` on the build host, the same paths the unit files and tests
use. Another layout works, but then you must change the same paths in the unit files and in `driver.py`'s two path
constants before you publish (see [tools/tablegen/README.md](../tools/tablegen/README.md), "Install").

## What you must have

| Thing | Version or pin | Where it comes from |
|---|---|---|
| This repository | the commit you deploy (`main`) | GitHub, `MudXtra/mudmap` |
| The 15 mapped repositories | their default branches (maps, lookups) and their latest releases (tables) | GitHub; the list is `src/MudMaps.Server/MapsOptions.cs` and `tools/refresh_repos.py` |
| A Linux x86-64 build host with a systemd user manager | the scripts publish `linux-x64`; the table units check for x86-64 | |
| .NET SDK | exactly `10.0.116`, unpacked at `/usr/lib/dotnet` | `deploy/build-toolchain.txt` (`dotnet-root`, `sdk-version`); see "The SDK" below |
| graphify, for the maps | `graphifyy` 0.9.124 | `uv tool install graphifyy==0.9.124` |
| graphify, inside the image | `graphifyy[mcp]` 0.9.108, hash-locked | `deploy/graphify/requirements.in` and `requirements.lock`; the image installs it |
| Python | 3.11 or newer on the build host (3.12.13 inside the image) | your distribution |
| Host tools | `git`, `bash`, `uv`, `zstd`, GNU coreutils, `acl` (`getfacl`), `curl` | your distribution |
| Docker with the compose plugin | any current release | your distribution |
| Base images | pinned by digest | `deploy/Dockerfile` |
| A production host with Docker | can be the build host | |
| A TLS reverse proxy and a DNS name | your choice | |

### The SDK

The build entry and `tools/test.sh` refuse any SDK but the one in `deploy/build-toolchain.txt`, and the image build
stages its own `global.json` with `rollForward: disable`. There is no `global.json` in the repository on purpose.
Install that exact SDK at `/usr/lib/dotnet`:

```bash
curl -fLO https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.116/dotnet-sdk-10.0.116-linux-x64.tar.gz
echo "<the sha512 from the .NET 10.0 release page for SDK 10.0.116>  dotnet-sdk-10.0.116-linux-x64.tar.gz" \
  | sha512sum -c - && sudo mkdir -p /usr/lib/dotnet && sudo tar -xzf dotnet-sdk-10.0.116-linux-x64.tar.gz -C /usr/lib/dotnet
/usr/lib/dotnet/dotnet --version                  # 10.0.116
```

To move to a newer SDK, change `deploy/build-toolchain.txt` in a reviewed commit; nothing else picks the SDK.

### Secrets

By name only (the values are with the owner, never in this repository):

| Secret | Used as | Without it |
|---|---|---|
| `github-token` | a GitHub token with public, read-only access, in the file `<stack>/secrets/github-token`, read by `Maps__GitHubTokenFile` | the site runs, but shows no live pull requests and the PR tools answer without live data (step 8 shows the no-token setup) |

Nothing else is secret. The image needs no registry login (its bases are public), and the MCP server (Model Context
Protocol: the endpoint AI agents call) has no sign-in.

## The steps

### 1. Get the repository and check its pin

Do [step 6a](#6-first-install-of-the-table-root-and-the-nightly-tables) first: it is the only part that needs root,
and it creates the account and the `/mnt/mudmaps` folders the steps below write to. Then run this step and steps 2
to 6 as that account.

```bash
git clone https://github.com/MudXtra/mudmap.git /mnt/mudmaps/repos/mud-maps
cd /mnt/mudmaps/repos/mud-maps
C=$(git rev-parse HEAD)                                     # the full 40-character commit you deploy
if python3 -I tools/tablegen/table_version.py check; then
  python3 -I tools/tablegen/table_version.py print
  git worktree add --detach /mnt/mudmaps/worktrees/mud-maps "$C"   # the reviewed checkout Q6 reads (step 6)
else
  echo "pin check failed: no worktree was made"
fi
```

Expect `1/v3` and a new worktree. If the pin check fails, stop: read its message and do not go on to step 2. `1/v3` is the table identity the server will look for (`<table root>/t1-v3`). `$C` is
"the commit" everywhere below; `<commit12>` is its first 12 characters (`${C:0:12}`).

### 2. Build and test

Run the tests with a plain absolute `HOME` (no `..`, no link, no world-writable folder on its path): the table
readers and writers refuse other paths by design, and the tests make their fixtures under `HOME` (or under
`MUDMAPS_TEST_TMP` if you set it, which has the same rule).

The quick check needs only this repository:

```bash
export PATH=/usr/lib/dotnet:$PATH DOTNET_ROOT=/usr/lib/dotnet
dotnet --version                           # 10.0.116
dotnet build MudMaps.slnx -c Release
dotnet test MudMaps.slnx -c Release --no-build --filter "Category!=InternalRepos"
python3 -m unittest discover -s tools/tablegen -p 'test_*.py'
python3 -m unittest discover -s tools/build -p 'test_*.py'
python3 -I tools/test_refresh_repos.py
python3 -I tools/frozen-repos/test_build_frozen_root.py
```

Expect `0 Error(s)` from the build, two `Passed!` lines (`MudMaps.Shared.Tests`, `MudMaps.Server.Tests`) with
`Failed: 0`, and `OK` from each Python suite (some tests skip on a host without the reference layout, and three skip
without the internal commit `beb655a`; see the README, "Tests").

The full suite also needs the frozen clone root: the 13 repositories of `tools/frozen-repos/pins.txt`, each checked
out at its pinned commit. Fetch the full content of each pin into a disposable source folder, then build the root
from it. The builder refuses partial clones (the ones `refresh_repos.py` makes in step 3) and stops with exit 1 if any
checkout is incomplete:

```bash
SOURCE=/mnt/mudmaps/tmp/pinned-sources      # disposable; must not exist yet
FROZEN=/mnt/mudmaps/frozen-repos            # new or empty
while read -r repo commit branch; do
  [ -z "$repo" ] && continue
  git init --quiet --initial-branch="$branch" "$SOURCE/$repo"
  git -C "$SOURCE/$repo" -c fetch.fsckObjects=true fetch --quiet --depth=1 --no-tags \
    "https://github.com/$repo.git" "$commit"
  git -C "$SOURCE/$repo" update-ref "refs/heads/$branch" "$commit"
  echo "fetched $repo $commit"
done < tools/frozen-repos/pins.txt
tools/frozen-repos/build-frozen-root.sh "$FROZEN" "$SOURCE"; echo "exit $?"
MUDMAPS_REPOS_ROOT="$FROZEN" tools/test.sh
git status --short src/MudMaps.City src/MudMaps.Stars
```

Expect 13 `fetched` lines (about a minute), then 13 `owner/repo commit branch` lines and `exit 0` from the builder
(Git warns `source repository is shallow, ignoring --local`; that is expected), then `test.sh: exit 0`. The last line
usually prints nothing. A local build can rewrite the two apps' `packages.lock.json`; if it lists them, undo that with
`git checkout -- src/MudMaps.City/packages.lock.json src/MudMaps.Stars/packages.lock.json` (the image build needs the
committed lock files). `$SOURCE` can be deleted once the root is built.

### 3. Clone and map the repositories

Use a data root that holds nothing else: `refresh_repos.py` hard-resets its clones and removes untracked and ignored
files in them. It finds `graphify` on `PATH` (`uv tool install` puts it in `~/.local/bin`) or takes `--graphify`.

```bash
python3 tools/refresh_repos.py --root /mnt/mudmaps/InternalRepos --dry-run    # what it will do
```

Read what it will do. Only if that is what you expect (and it exited 0), run it for real:

```bash
python3 tools/refresh_repos.py --root /mnt/mudmaps/InternalRepos
```

Expect a JSON report at the end with `"ok"` for all 15 repositories and `"merge": "ok"`, exit 0. You now have
`/mnt/mudmaps/InternalRepos/<owner>/<repo>/graphify-out/graph.json` for each repository and
`/mnt/mudmaps/InternalRepos/_merged/mud/graph.json` (the merged graph the research tools read). The first run takes a
while (MudBlazor is the largest). These 15 repositories are the maps and lookups; the 13 in `pins.txt` are only the
test fixture.

### 4. Publish the table generator

Run the build entry from [deploy/README.md](../deploy/README.md) ("The build entry") with
`MM_REPO=/mnt/mudmaps/repos/mud-maps`, `MM_COMMIT=<the full 40-character commit>`, `MM_MODE=publish-generator` and
`MM_OUT=/mnt/mudmaps/tools/mudmaps-tablegen` (an existing folder). Paste the sequence exactly; change only those
four values.

Expect exit 0 and a new folder `/mnt/mudmaps/tools/mudmaps-tablegen/generator-<commit>.d/` holding `gen/`,
`gen.sha256`, `PROVENANCE` and `BUILD_ENV`. Write the commit and the content of `gen.sha256` into your deploy record
now, somewhere off this host (step 6 needs them as values you trust, not as files on this disk).

### 5. Build the lookup index

```bash
G=/mnt/mudmaps/tools/mudmaps-tablegen/generator-<commit>.d/gen/MudMaps.TableGen
python3 tools/refresh_repos.py --root /mnt/mudmaps/InternalRepos \
  --generator "$G" --lookup /mnt/mudmaps/state/mudmaps-lookup
```

Expect `"lookup": "ok"` in the report and about 30 shard files plus `index.json` in
`/mnt/mudmaps/state/mudmaps-lookup` (the type and member search the lookup tools read).

Then run this command every hour, so the maps and lookups follow the repositories; the server notices new graphs by
itself. A systemd user timer, as the tables user (not tested on a live host here; `systemd-analyze --user verify`
accepts both files):

```ini
# ~/.config/systemd/user/mudmaps-refresh.service
[Unit]
Description=Mud Maps: refresh clones, graphs and the lookup index
[Service]
Type=oneshot
Environment=PATH=%h/.local/bin:/usr/bin:/bin
WorkingDirectory=/mnt/mudmaps/repos/mud-maps
ExecStart=/usr/bin/python3 tools/refresh_repos.py --root /mnt/mudmaps/InternalRepos --generator <G> --lookup /mnt/mudmaps/state/mudmaps-lookup

# ~/.config/systemd/user/mudmaps-refresh.timer
[Unit]
Description=Mud Maps: hourly refresh
[Timer]
OnCalendar=hourly
Persistent=true
[Install]
WantedBy=timers.target
```

`<G>` is the full path from the first line of this step. Then `systemctl --user daemon-reload` and
`systemctl --user enable --now mudmaps-refresh.timer`, in a shell set up as the start of step 6c says (without it,
`systemctl --user` cannot reach the user manager).

### 6. First install of the table root and the nightly tables

The nightly tables run as user units of one dedicated account (the "tables user", `mudmaps` below). Each step says
what to run; [deploy/DEPLOY-CHECKLIST.md](../deploy/DEPLOY-CHECKLIST.md) sections D and F explain why. Not tested
here end to end on a fresh host: the commands are the ones the reference host runs, and the unit render below was
compared byte for byte with the reference host's installed v3 unit (only comments and one host-only path differ).

**Who runs what.** 6a: an operator account with sudo (or root). Steps 1 to 5 and 6b to 6e: `mudmaps`.
Steps 7 to 9: an operator account in the `docker` group that can also use sudo (or root), never `mudmaps`.
Membership in the `docker` group is equivalent to root on that host, so add only accounts you would trust with root.

**Variables for 6b to 6e.** Shell variables do not survive a new shell (`sudo -iu mudmaps` starts one). Paste this
into every new `mudmaps` shell before any block of 6b to 6e:

```bash
C=$(git -C /mnt/mudmaps/worktrees/mud-maps rev-parse HEAD)   # the commit from step 1; compare it with your deploy record
T=/mnt/mudmaps/tools/mudmaps-tablegen
R=/mnt/mudmaps/state/mudmaps-tables
GS=$(cat "$T/generator-$C.d/gen.sha256")                     # must equal the gen.sha256 in your deploy record (step 4)
echo "$C $GS"
```

**6a. Account and folders (root).** The units start only when `/mnt/mudmaps` is a mount point
(`ConditionPathIsMountPoint=/mnt/mudmaps`; when the condition fails, systemd skips the run instead of failing it). A
plain folder does not count. Either mount a separate disk or partition there, or bind-mount a folder onto it. A bind
mount does count. For example, with `/srv/mudmaps-data` as the real folder:

```bash
sudo install -d -m 0755 /srv/mudmaps-data /mnt/mudmaps
echo '/srv/mudmaps-data  /mnt/mudmaps  none  bind  0  0' | sudo tee -a /etc/fstab
sudo systemctl daemon-reload && sudo mount /mnt/mudmaps
mountpoint /mnt/mudmaps                                # /mnt/mudmaps is a mountpoint
```

The account's group must be private: no members and no one else's primary group.

```bash
sudo useradd --create-home --user-group --shell /bin/bash mudmaps
sudo loginctl enable-linger mudmaps                  # user timers run without a login
sudo install -d -o mudmaps -g mudmaps -m 0775 /mnt/mudmaps /mnt/mudmaps/state /mnt/mudmaps/tools
getent group mudmaps                                 # mudmaps:x:<gid>:   (nothing after the last colon)
getent passwd | awk -F: -v g="$(id -g mudmaps)" '$4==g {print $1}'   # mudmaps only
getfacl -p /mnt/mudmaps /mnt/mudmaps/state /mnt/mudmaps/tools   # only user::, group:: and other:: lines
```

Record the rest of the account evidence that checklist section C step 2 lists (`nsswitch.conf` and the userdb
folders); the generator refuses a folder whose account sources it cannot verify.

Do steps 1 to 5 and 6b to 6e as `mudmaps` (for example `sudo -iu mudmaps`; step 1 sends you here first), so the
tools folder and the table root are writable by that account alone. Steps 7 to 9 are not for this
account (see "Who runs what" above).

**6b. Table root, folder and lock.**

```bash
install -d -m 0755 "$R" "$R/t1-v3"
install -m 0600 /dev/null "$R/.tablegen-driver.lock"     # never delete or replace it later
```

**6c. The driver and the live unit.** First, the user manager. `systemctl --user` and the Q6 command reach
`mudmaps`'s user manager through its runtime folder. A shell from `sudo -iu mudmaps` does not set that folder, so
`systemctl --user` stops with "Failed to connect to user scope bus". With linger on (6a), the folder exists. In every
`mudmaps` shell that runs `systemctl --user`, here, in 6d and 6e, and in step 5, run this first:

```bash
export XDG_RUNTIME_DIR=/run/user/$(id -u)
systemctl --user show -P Version                         # a version number, not "Failed to connect"
```

(A login through `sudo machinectl shell mudmaps@` sets it by itself.) Not run as `mudmaps` when this guide was
written; the test host has no such account. The same two lines were checked on another lingering account: without
`XDG_RUNTIME_DIR` the version check fails with that message, and with the export it prints the version.

The driver is installed under its commit's name, read-only. The unit is the reviewed template rendered by the same
function Q6 checks against:

```bash
cd /mnt/mudmaps/worktrees/mud-maps
install -m 0444 tools/tablegen/driver.py "$T/driver-$C.py"
D=$(sha256sum "$T/driver-$C.py" | cut -d' ' -f1)
mkdir -p ~/.config/systemd/user
python3 -I -c '
import sys; sys.path.insert(0, "tools/tablegen"); import driver
c, d, g, out = sys.argv[1:5]
t = open("tools/tablegen/mudmaps-tablegen.service", encoding="utf-8").read()
open(out, "x", encoding="utf-8").write(driver.render_unit(t, c, d, g, "t1-v3", True))
' "$C" "$D" "$GS" ~/.config/systemd/user/mudmaps-tablegen.service
install -m 0444 tools/tablegen/mudmaps-tablegen.timer ~/.config/systemd/user/mudmaps-tablegen.timer
chmod a-w ~/.config/systemd/user/mudmaps-tablegen.service
systemctl --user daemon-reload
systemctl --user cat mudmaps-tablegen.service | grep -c "driver-$C.py $D --tables $R/t1-v3 "   # 1
```

Do not enable the timer yet.

**6d. Q6, the preflight of the installed unit.** Q6 is the command in
[DEPLOY-CHECKLIST.md section F.4](../deploy/DEPLOY-CHECKLIST.md#f4-the-q6-command), run as `mudmaps` between 08:00
and 21:00 America/Chicago. It reads the checkout made in step 1 (`/mnt/mudmaps/worktrees/mud-maps`), so `W` in it is
already right. Fill in its `<…>` values, and for this first install change the last line of the body to end in
`--unit mudmaps-tablegen.service --live-repointed --tables-dir t1-v3 --started "$S"`.

The anchors must not come from this host's own copy, which is what Q6 checks. Make them on another machine from a
fresh clone of the same commit, and keep them in your deploy record:

```bash
git clone https://github.com/MudXtra/mudmap.git anchors && cd anchors
for f in q6-copy.py tablegen-preflight.sh driver.py driver-loader.py mudmaps-tablegen-next.service mudmaps-tablegen.service; do
  printf '%s  %s\n' "$(git show "<commit>:tools/tablegen/$f" | sha256sum | cut -d' ' -f1)" "$f"
done
```

`<GEN SHA256>` is the `gen.sha256` value you recorded in step 4. Expect a last line that begins `Q6 passed`. Then run
the end check (section F.6). Anything else: stop, leave the timer off, and read section F.

**6e. First night by hand, then the timer.** Three separate blocks. Paste one, read its output, then go on.

(a) Run the service once by hand and read how it ended. The unit is `Type=oneshot`, so `start` waits for the whole
run (up to about 20 minutes) and returns non-zero for any exit status other than 0, including 10:

```bash
systemctl --user start mudmaps-tablegen.service; echo "start exit $?"
systemctl --user show -p Result -p ExecMainStatus mudmaps-tablegen.service
journalctl --user -u mudmaps-tablegen.service -n 20 --no-pager
```

- `start exit 0`, `ExecMainStatus=0`: settled and indexed. Go to (b).
- `start exit 1` ("Job ... failed because the control process exited with error code"), `Result=exit-code`,
  `ExecMainStatus=10`, and the journal ends with an `indexed; ...` line followed by `left for the next night: ...`:
  the index was written and a few libraries wait for the next night. This is the expected first-night outcome too.
  Go to (b).
- Any other `ExecMainStatus` (1 for a fingerprint refusal, 2, 3, 4, 11), or 10 without those two journal lines: a real
  failure. Stop here, leave the timer off, and read [DEPLOY-CHECKLIST.md section F](../deploy/DEPLOY-CHECKLIST.md).

(b) Check what the run wrote:

```bash
grep -o '"build": *"[^"]*"' "$R/t1-v3/index.json"     # "build":"1/v3"
ls "$R/t1-v3" | grep -v @ | grep -c '\.api\.json$'    # libraries
ls "$R/t1-v3" | grep -c '@.*\.api\.json$'             # releases
```

Expect `"build":"1/v3"`, one `<owner>.<repo>.api.json` per library and one `<owner>.<repo>@<version>.api.json` per
release (with status 10, the ones the journal named are still missing). A missing `index.json` or a different build:
stop, leave the timer off, read section F.

(c) Only when (a) ended with 0 or the status-10 case above and (b) is good, turn on the timer:

```bash
systemctl --user enable --now mudmaps-tablegen.timer
systemctl --user list-timers mudmaps-tablegen.timer --no-pager   # NEXT shows tonight's 03:30
```

### 7. Build the image

Steps 7 to 9 run as an operator account in the `docker` group that can use sudo (or as root), not as `mudmaps`. The
build entry reads `MM_REPO` with git under no global or system configuration, so git's ownership check applies and no
`safe.directory` setting can lift it. Give the operator its own clone of the same commit, and use it as `MM_REPO` and
as `M` in steps 8 and 9:

```bash
M=/home/<operator>/mud-maps                                       # any folder of the operator's own; no link on its path
git clone https://github.com/MudXtra/mudmap.git "$M" && git -C "$M" checkout --detach <the full 40-character commit>
```

(The ownership rule is git's documented behaviour; it was not reproduced with a second account here.)

Run the same build entry with `MM_REPO=$M` written out as a full path, `MM_MODE=build-image` and
`MM_OUT=<an existing artifacts folder>`.

Expect exit 0 and `<artifacts>/<commit12>-g0.9.108/` holding `IMAGE_ID`, `COMMIT`, `SHA256SUMS`, `TABLES_IDENTITY`
(`1/v3`), `BUILD_ENV`, `FILES.sha256`, the logs and `mudmaps-<commit12>-g0.9.108.tar.zst`. `docker image ls mudmaps`
shows `mudmaps:<commit12>-g0.9.108` with the ID in `IMAGE_ID`. Write `IMAGE_ID` and the `.tar.zst` sha256 into your
deploy record: later checks compare against that record, not against files that sit next to the image.

On another production host: copy over the artefact folder and, from `$M`, `deploy/compose.yaml` and
`deploy/preflight-tables.sh` (steps 8 and 9 need nothing else from the repository). Put the two files in a folder
there (keep `preflight-tables.sh` executable) and let no one but the operator write to them: the folder owned by the
operator and not group- or world-writable, `compose.yaml` mode 0644, `preflight-tables.sh` mode 0755. Set `M` so that `$M/deploy/compose.yaml` and `$M/deploy/preflight-tables.sh` name them. Then follow
[DEPLOY.md](DEPLOY.md), "Swap", step 1 (`sha256sum -c SHA256SUMS`, `zstd -d`, `docker load -i`, compare the ID with
your record).

### 8. The production host

The container runs as uid and gid `1654`. Its state folder and its token file must be readable by that uid; Compose
bind-mounts the token file as it is on the host.

```bash
S=/srv/stacks/mudmaps                                   # any folder
sudo install -d -o "$(id -u)" -g "$(id -g)" -m 0755 "$S"   # owned by you: the lines below need no sudo
sudo install -d -m 0755 "$S/secrets"                    # root's; only the token goes in, with sudo
sudo install -d -o 1654 -g 1654 -m 0700 "$S/state"
cp "$M/deploy/compose.yaml" "$S/compose.yaml"
sed -i "s/__TAG__/<commit12>-g0.9.108/" "$S/compose.yaml"
```

The token, either:

```bash
# with a token: paste it, then Ctrl-D
sudo install -o 1654 -g 1654 -m 0400 /dev/stdin "$S/secrets/github-token"
# without a token: an empty file (the site runs; no live pull requests)
sudo install -o 1654 -g 1654 -m 0400 /dev/null "$S/secrets/github-token"
```

The file must exist (Compose refuses to start without it) and must be readable by uid 1654: an unreadable file stops
the server at start-up. Only the three `sudo` lines above and these token lines need root. The rest of this step
runs as the operator account that ran the first `sudo install` (it owns `$S`) and is in the `docker` group.

Write `$S/.env` as yourself, no sudo (see [DEPLOY.md](DEPLOY.md) for every name):

```bash
MUDMAPS_STACK_DIR=/srv/stacks/mudmaps
MUDMAPS_REPOS_DIR=<read-only view of /mnt/mudmaps/InternalRepos>
MUDMAPS_LOOKUP_DIR=<read-only view of /mnt/mudmaps/state/mudmaps-lookup>
MUDMAPS_TABLES_DIR=<read-only view of /mnt/mudmaps/state/mudmaps-tables>
MUDMAPS_BIND_ADDR=<the address your reverse proxy reaches>
MUDMAPS_FRAME_ANCESTOR=                    # empty unless another site frames this one (see DEPLOY.md, "Upgrading")
```

If the production host is not the build host, the three data folders reach it as read-only mounts (a network share or
a bind mount into a container host). The container must be able to read them as "other".

Check what Compose will run: `docker compose -p mudmaps --env-file "$S/.env" -f "$S/compose.yaml" config` prints
the service with your paths and no error.

### 9. Check the tables, then start

```bash
A=<artifacts>/<commit12>-g0.9.108
if "$M/deploy/preflight-tables.sh" --image "$(cat "$A/IMAGE_ID")" --recorded-id "$A/IMAGE_ID" --tables <MUDMAPS_TABLES_DIR>; then
  docker compose -p mudmaps --env-file "$S/.env" -f "$S/compose.yaml" up -d
else
  echo "preflight failed: the stack was NOT started"
fi
```

Expect a line `preflight-tables: <image> reads 1/v3 as 1654:1654 from <root> ...`, then `preflight-tables: pass ...`,
then a running container `mudmaps`. If preflight fails, Compose is not run: stop, read the `preflight-tables:` line
it printed, fix that, and do not start the container by hand. `--recorded-id` should name a copy of `IMAGE_ID` from your deploy record when you have one.

### 10. The front door

Point your reverse proxy (TLS) at `MUDMAPS_BIND_ADDR:8840`, and the DNS name at the proxy. The app sets its own
security headers (CSP, the Content Security Policy, included); the proxy only forwards.

## How do I know it worked

On the public name (or `http://<MUDMAPS_BIND_ADDR>:8840` before the proxy is up):

- [ ] `curl -s <site>/api/health` shows `"ready":true`, `areas` above 100, `"research":"ready"`,
      `"components":"ready"` and `"componentsStale":0`. With a token also `"prsLive":true` and a `tokenExpiresAt`
      date; without one, `"prsLive":false` and `tokenExpiresAt` null, which is expected.
- [ ] `<site>/space/` and `<site>/city/` show the maps with all 15 repositories.
- [ ] `<site>/space/connect` shows the MCP address.
- [ ] `curl -s <site>/api/v1/tools` lists 12 tools.
- [ ] `<site>/skills/index.json` answers 404: the stock compose file leaves the downloadable skills off on purpose.
      Turn them on only for approved versions (DEPLOY.md, "Host configuration"); then it lists the versions in
      `skills/published.json`, and the Connect page shows the three skills.
- [ ] `systemctl --user list-timers` as `mudmaps` on the build host shows the nightly table timer and the hourly
      refresh timer.
- [ ] The next morning, `t1-v3/index.json` has a new `generatedAt`.

## What this repository cannot bring back

| Lost thing | What it means | Where it is kept |
|---|---|---|
| The public visit and call counters (`Usage__StateFile`, `stats.json`) | the figures on the site start again from zero | only in the production stack's `state/` folder; back it up yourself |
| The GitHub token | no live pull requests until a new one is made | with the owner |
| The production compose copy and `.env` | rebuilt from `deploy/compose.yaml` and step 8; any approved frame origin and switches (skills) must come from the owner's record | on the production host |
| Reverse proxy, TLS, DNS | rebuilt by hand (step 10) | with the owner |
| Old images (rollback targets) | a rebuild of the same commit gives a new image with a new ID; there is nothing older to roll back to | on the production host |
| Old table sets, graphs and lookups | rebuilt from today's repositories and releases; a release removed from NuGet or GitHub since cannot be read again | the build host |
