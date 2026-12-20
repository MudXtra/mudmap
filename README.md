# Mud Maps

**Interactive maps of the MudBlazor ecosystem's code, lit by the last 30 days of pull requests, plus an open MCP server
that lets AI agents look up that code.**

Live at **<https://mudmap.coderproject.org>**: [Space](https://mudmap.coderproject.org/space/) ·
[City](https://mudmap.coderproject.org/city/) · [Connect an agent](https://mudmap.coderproject.org/space/connect)

It is for two kinds of visitor:

- **People** who want to see how MudBlazor and the libraries around it are put together, and where work is happening
  right now. Each repository's code graph becomes *areas* (component folders) and *rooms* (code communities), and open
  pull requests are drawn over them file by file.
- **AI coding agents** that write or review MudBlazor code. They connect to the MCP server and ask real questions
  ("what parameters does `MudDataGrid` take in the released version?", "which PRs touch this file?") instead of
  guessing.

The repository holds two halves that share one data model:

1. **The site and its server**: two Blazor WebAssembly apps (Space and City) and an ASP.NET Core server that builds
   the map, serves the apps, the MCP endpoint and the downloadable agent skills.
2. **The tables and maps tooling**: the scripts and the generator that turn the mapped repositories into the data the
   server reads (code graphs, a symbol lookup index, and the nightly component API tables).

![The Space map](docs/images/space.png)

## Contents

- [A short tour](#a-short-tour)
- [How the pieces fit](#how-the-pieces-fit)
- [Quick start (no secrets, about 10 minutes)](#quick-start-no-secrets-about-10-minutes)
- [Configuration reference](#configuration-reference)
- [The data pipeline and the table identity](#the-data-pipeline-and-the-table-identity)
- [Deploy](#deploy)
- [Operate](#operate)
- [Tests](#tests)
- [Rebuilding from nothing](#rebuilding-from-nothing)
- [Contributing, security, license](#contributing-security-license)

## A short tour

| What | Where | What it does |
|---|---|---|
| **Space** | `/space/` (`src/MudMaps.Stars`) | One star per repository with its code in orbit; moons are pull requests. |
| **City** | `/city/` (`src/MudMaps.City`) | Every repository as one city, lit by pull request activity. |
| **MCP server** | `POST /mcp` | Open, rate limited, no sign-in. 12 tools over the 15 mapped repositories (list below). The same tools are plain HTTP at `/api/v1/tools` and `/api/v1/openapi.json`. |
| **Connect page** | `/space/connect` | How to add the MCP server to an agent, and the skill downloads. An agent-readable version is at `/space/connect?agent`. |
| **Skills** | `/skills/index.json` (`skills/`) | Three downloadable agent skills, each pinned by sha256 in `skills/published.json`. |

The 12 MCP tools:

| Group | Tools |
|---|---|
| Code graph | `query_graph`, `get_node`, `get_neighbors` |
| Pull requests | `list_prs`, `get_pr_impact`, `triage_prs` |
| Component API (released versions) | `list_components`, `component_api` |
| Symbol lookup (default branches) | `find_symbol`, `find_derived`, `find_bases`, `find_usages` |

The three skills (in `skills/<name>/<version>/`):

| Skill | Version | For |
|---|---|---|
| `mud-component-api` | 1.0.1 | Check MudBlazor and Mud-family component APIs before code is written, ported or reviewed. |
| `mud-pr-review` | 1.1.0 | Review a pull request to a Mud-family repository the way its maintainers do; ends with "Merge: yes" or "Merge: no". |
| `mud-transform` | 1.0.0 | Translate a design or another component library (shadcn/ui, MUI, Angular Material…) to MudBlazor. |

![The Connect page](docs/images/connect.png)

The mapped repositories are the 15 in `src/MudMaps.Server/MapsOptions.cs` (MudBlazor, MudBlazor.Extensions, CodeBeam
Extensions, MudX, TryMudBlazor, Heron Calendar, Templates, Static Inputs, ThemeManager, UltimateAuth, MudEx
RichTextEditor, ThemeCreator, Markdown, LottiePlayer, Icons). `tools/refresh_repos.py` holds the same list, and a test
keeps the two equal.

## How the pieces fit

```mermaid
flowchart LR
  subgraph tooling["Tables and maps tooling (runs on a build host)"]
    GH[(GitHub: the 15 repositories)]
    RR["tools/refresh_repos.py<br/>clones + graphify graphs"]
    LK["MudMaps.TableGen lookup<br/>symbol lookup index"]
    TG["MudMaps.TableGen (nightly unit)<br/>component tables t1-v3"]
    GH --> RR --> LK
    GH --> TG
  end
  subgraph site["The site (one container)"]
    SV["MudMaps.Server<br/>map, MCP, /skills, health"]
    GF["graphify child<br/>127.0.0.1:8841"]
    AP["Space + City<br/>(Blazor WASM)"]
    SV --> GF
    SV --> AP
  end
  RR -- "repos + merged graph (read-only)" --> SV
  LK -- "lookup index (read-only)" --> SV
  TG -- "table root (read-only)" --> SV
  GH -- "pull requests (read-only token)" --> SV
```

The projects and their references (from the `.csproj` files):

| Project | Kind | References |
|---|---|---|
| `src/MudMaps.Server` | ASP.NET Core server | Tables, AgentText |
| `src/MudMaps.Stars` (Space) | Blazor WebAssembly app | Shared |
| `src/MudMaps.City` | Blazor WebAssembly app | Shared |
| `src/MudMaps.Shared` | Razor class library: data service, layout, panels | none |
| `src/MudMaps.AgentText` | The agent-readable text of the Connect page | Shared |
| `src/MudMaps.Tables` | Component table format, reader and builder | none |
| `src/MudMaps.TableGen` | The table and lookup generator (console) | Tables |
| `tests/MudMaps.Server.Tests` | xUnit | Server, Shared, TableGen, Tables |
| `tests/MudMaps.Shared.Tests` | xUnit | Shared, AgentText |

```mermaid
flowchart BT
  Server --> Tables
  Server --> AgentText --> Shared
  Stars --> Shared
  City --> Shared
  TableGen --> Tables
```

Other folders: `deploy/` (Dockerfile, compose file, image build, table preflight, deploy checklist), `tools/`
(publishing, the build entry, the refresh script, the nightly table units and their tests), `skills/` (the
downloadable skills), `docs/` (this README's images, [DEPLOY.md](docs/DEPLOY.md), [REBUILD.md](docs/REBUILD.md)).

## Quick start (no secrets, about 10 minutes)

You need Linux, git, Python 3, and the **.NET SDK 10.0.116**, the version in `deploy/build-toolchain.txt`. A local
build can rewrite the two apps' `packages.lock.json` (it may pick an older WebAssembly pack than the image build's
locked restore expects). If `git status` shows them modified after a build, undo that with
`git checkout -- src/MudMaps.City/packages.lock.json src/MudMaps.Stars/packages.lock.json` and never commit it. For map data you also need
[graphify](https://pypi.org/project/graphifyy/) (`uv tool install graphifyy==0.9.124`). No GitHub token is needed:
without one, the map shows code but no live pull requests.

```bash
git clone https://github.com/MudXtra/mudmap.git && cd mudmap
dotnet --version                       # 10.0.116

# 1. Build and test (about 1 to 3 minutes)
dotnet build MudMaps.slnx -c Release
dotnet test MudMaps.slnx -c Release --no-build --filter "Category!=InternalRepos"

# 2. Publish the two apps and a self-contained server to ./artifacts (about 1 minute).
#    publish.sh uses the SDK in $DOTNET_ROOT (default ~/.dotnet) and refuses one outside the pinned band.
DOTNET_ROOT=$(dirname "$(readlink -f "$(command -v dotnet)")") tools/publish.sh

# 3. Map data for one small repository (seconds; all 15 take much longer)
python3 tools/refresh_repos.py --root "$PWD/data/repos" --repo MudXtra/LottiePlayer --skip-merge

# 4. Run the server
Urls=http://127.0.0.1:8850 \
Maps__ReposRoot="$PWD/data/repos" \
Maps__Sites__space="$PWD/artifacts/site/space" \
Maps__Sites__city="$PWD/artifacts/site/city" \
Usage__StateFile="$PWD/data/stats.json" \
  artifacts/server/MudMaps.Server
```

What a good run prints (from a real run on a clean checkout; your numbers will differ):

```text
Passed!  - Failed:     0, Passed:   238, Skipped:     0, Total:   238 - MudMaps.Shared.Tests.dll (net10.0)
Passed!  - Failed:     0, Passed:  1337, Skipped:     0, Total:  1337 - MudMaps.Server.Tests.dll (net10.0)
dotnet: /usr/lib/dotnet/dotnet 10.0.116
server runtime: 10.0.16
{ "root": ".../data/repos", "repos": { "MudXtra/LottiePlayer": "ok" }, "merge": null, "lookup": null }
```

The filter leaves out the `InternalRepos` tests, which need the reference clones (see [Tests](#tests)). Then, in
another shell:

```bash
curl -s http://127.0.0.1:8850/api/health
# {"ready":true,"version":"…","areas":4,"rooms":17,"prsLive":false,"tokenExpiresAt":null,…,
#  "research":"disabled","components":"off","componentsStale":0,…}
```

and open <http://127.0.0.1:8850/space/>. What you get, and what you don't:

- Present: the map of every repository whose graph is under `Maps__ReposRoot`, the City and Space apps, `/api/map`,
  `/api/health`.
- Off until configured: pull requests (needs a token), the MCP research tools (`Maps__Research__Enabled`, needs the
  graphify child that the container image carries), component tables, the lookup index and `/skills`
  (each has its own switch; see below).

For app work without the server, `dotnet run --project src/MudMaps.Stars` (or `City`) runs one app on its own; it
falls back to a bundled snapshot when no server answers.

## Configuration reference

Every option is read from `appsettings.json` and can be overridden by an environment variable: `:` becomes `__`
(for example `Maps:Research:Enabled` → `Maps__Research__Enabled`). Defaults below are the code defaults; the container
image sets a few of its own (marked *image*).

**Only one value is a secret:** the GitHub token, given as a *file path* in `Maps__GitHubTokenFile`. Use a token with
public, read-only access. Never put the token itself in configuration, compose or `.env`.

### `Maps` (`src/MudMaps.Server/MapsOptions.cs`)

| Option | Default | Meaning |
|---|---|---|
| `Maps__ReposRoot` | `repos` (*image*: `/data/InternalRepos`) | Folder holding `<owner>/<repo>/graphify-out/graph.json` for each mapped repository |
| `Maps__PathBase` | empty | URL prefix when the site is not at `/` (must match `MUDMAPS_PATH_BASE` given to `tools/publish.sh`) |
| `Maps__FrameAncestors__0`, `__1`, … | none | https origins allowed to frame the site (CSP `frame-ancestors`); none means only the site itself |
| `Maps__Aliases__<name>` | `stars` → `space` | Extra URL segments that redirect to an app |
| `Maps__Repos__…` | the 15 repositories | The mapped repositories (name, display name, area budget) |
| `Maps__WindowDays` | `30` | How far back pull requests are shown |
| `Maps__GraphPollSeconds` | `60` | How often the graphs are checked for changes |
| `Maps__PullRequestRefreshMinutes` | `10` | How often pull requests are fetched |
| `Maps__GitHubTokenFile` | none | **Secret.** Path of a file holding a read-only GitHub token. Without it: no live pull requests |
| `Maps__Sites__<segment>` | `sites/city`, `sites/space` (*image*: `/site/city`, `/site/space`) | Folder of each published app |

### `Maps:Research`: the MCP tools (`src/MudMaps.Server/Research/ResearchOptions.cs`)

| Option | Default | Meaning |
|---|---|---|
| `Maps__Research__Enabled` | `false` | **Off switch** for `/mcp`, `/api/research` and `/api/v1/tools` |
| `Maps__Research__PublicHttpEnabled` | `true` | Off switch for the plain HTTP tool surface (`/api/v1/*`) alone |
| `Maps__Research__PublicBaseUrl` | empty | Public address used in generated links |
| `Maps__Research__MergedGraph` | empty | Merged graph the graphify child loads (`<ReposRoot>/_merged/mud/graph.json`) |
| `Maps__Research__Python`, `__Launcher`, `__ChildArgs`, `__ChildPath`, `__TempDir` | `/opt/graphify/...`, `/tmp/graphify` | How the graphify child is started (set by the image) |
| `Maps__Research__Port` | `8841` | Loopback port of the graphify child |
| `Maps__Research__MaxContexts` | `3` | Graph contexts kept warm |
| `Maps__Research__ClientCallsPerMinute` / `ClientConcurrency` | `30` / `1` | Per-client limits |
| `Maps__Research__GlobalCallsPerMinute` / `UpstreamQueue` | `300` / `8` | Whole-server limits |
| `Maps__Research__TriageCallsPerMinute` / `PrReadsPerMinute` / `V1ReadsPerMinute` | `2` / `60` / `60` | Limits per tool family |
| `Maps__Research__UpstreamTimeoutSeconds` / `OverallTimeoutSeconds` | `20` / `30` | Time limits per call |
| `Maps__Research__MaxRequestBytes` / `MaxResponseBytes` | `16384` / `262144` | Size limits |
| `Maps__Research__RssLimitMiB` | `1843` | The child is restarted above this memory |
| Probe and restart settings (`StartupProbeIntervalSeconds`, `StartupTimeoutSeconds`, `ProbeIntervalSeconds`, `ProbeTimeoutSeconds`, `FailedProbesBeforeRestart`, `UnresponsiveRestartSeconds`, `WarmTimeoutSeconds`, `RestartBackoffSeconds`, `BackoffResetSeconds`, `StopGraceSeconds`) | see the file | Child supervision |

### `Maps:Components`, `Maps:Lookup`, `Maps:Skills`, `Usage`

| Option | Default | Meaning |
|---|---|---|
| `Maps__Components__Enabled` | `false` | **Off switch** for the component API tools |
| `Maps__Components__TableDirectory` | none | The table root; the server reads `<root>/t1-v3` (its own format version) |
| `Maps__Components__LoadIntervalSeconds` / `LoadTimeoutSeconds` | `60` / `60` | How often and how long the tables are (re)loaded |
| `Maps__Lookup__IndexDirectory` | none | The symbol lookup index folder; unset means the `find_*` tools are off |
| `Maps__Skills__Enabled` | `false` | **Off switch** for `/skills`. A skill whose bytes differ from `skills/published.json` turns `/skills` off as a whole |
| `Usage__StateFile` | `/var/lib/mudmaps/stats.json` | Where the public visit and call counters are kept (the only writable path) |
| `Usage__FlushSeconds` | `60` | How often the counters are written |

`Urls` (default `http://127.0.0.1:8840`; *image*: `http://+:8080`) sets the listening address.

## The data pipeline and the table identity

The server never fetches code itself. Three kinds of data are prepared beside it and mounted read-only:

1. **Repository clones and code graphs.** `tools/refresh_repos.py` clones each mapped repository (blobless, hooks off,
   code never run), resets it to its default branch, and runs `graphify update` on it, which writes
   `graphify-out/graph.json`. It then merges the 15 graphs into `_merged/mud/graph.json`, the graph the MCP tools
   search. Run it on a timer (hourly works); the server notices changed graphs on its own.
2. **The symbol lookup index.** With `--generator` and `--lookup`, the same script runs `MudMaps.TableGen lookup`,
   which indexes types and members of the default branches for `find_symbol`, `find_derived`, `find_bases` and
   `find_usages`.
3. **The component tables.** Once a night, `MudMaps.TableGen` reads the *released* version of each library and writes
   one table per repository: every component, its parameters, events and methods, and where each came from. This
   runs as a locked-down systemd unit; see [tools/tablegen/README.md](tools/tablegen/README.md).

**The table identity `1/v3`, in plain words.** The tables are a file format, and the server must never read tables
written in a format it does not understand. So the format has a version, today **3**, recorded in
`src/MudMaps.Tables/table-version.txt` together with a hash of every file that can change the format (everything under
`src/MudMaps.Tables`, `src/MudMaps.TableGen` and `nuget.config`). `1/v3` means "identity scheme 1, format version 3".

- The generator writes into `<table root>/t1-v3/`; the server reads only that folder.
- `python3 -I tools/tablegen/table_version.py check` fails if covered files changed without a new pin record, so a
  format change cannot slip in unnoticed. `... print` prints the identity (`1/v3`).
- A new format version gets a new folder (`t1-v4`), so old and new servers can run side by side during a swap and
  a rollback still finds its own tables. The steps are in [deploy/DEPLOY-CHECKLIST.md](deploy/DEPLOY-CHECKLIST.md).

## Deploy

The short version (details in [docs/DEPLOY.md](docs/DEPLOY.md)):

1. **Build the image** only through the build entry in [deploy/README.md](deploy/README.md): a fixed command that
   exports one reviewed commit blob by blob and builds it with the pinned SDK and locked packages. The result is
   `mudmaps:<commit12>-g0.9.108`, an image tar, its `IMAGE_ID` and checksums.
2. **Prepare the host**: a stack folder with `state/` (owned by `1654:1654`) and `secrets/github-token`; the
   repositories, the lookup index and the table root, all mounted read-only.
3. **Copy `deploy/compose.yaml`** into the stack folder, put the image tag in it, and write a `.env` beside it with
   `MUDMAPS_STACK_DIR`, `MUDMAPS_REPOS_DIR`, `MUDMAPS_BIND_ADDR`, `MUDMAPS_TABLES_DIR`, `MUDMAPS_LOOKUP_DIR` and,
   optionally, `MUDMAPS_FRAME_ANCESTOR`. Missing values fail loudly.
4. **Check the tables** with `deploy/preflight-tables.sh` against the image ID, then
   `docker compose -p mudmaps -f <stack>/compose.yaml up -d`.
5. Put a TLS reverse proxy in front of the published port.

The container runs read-only as user `1654:1654` with every capability dropped, a 3 GiB memory limit and the graphify
child on loopback inside the same container.

## Operate

- **Health:** `GET /api/health` answers `ready`, `areas`, `rooms`, `prsLive`, `tokenExpiresAt`, `research`,
  `components`, `componentsStale`. `GET /api/status` reports the lookup index. A good server says `"ready":true`,
  `research` `ready` and `components` `ready` with `componentsStale` 0.
- **Rate limits** are built in (`src/MudMaps.Server/Program.cs` and the research limits above), and current research
  limits are public at `/api/research/limits`. Over the limit, a client gets HTTP 429.
- **Off switches**, no rebuild needed (set the variable, recreate the container): `Maps__Research__Enabled=false` (all
  MCP tools), `Maps__Research__PublicHttpEnabled=false` (HTTP tools only), `Maps__Components__Enabled=false`
  (component tools), remove `Maps__Lookup__IndexDirectory` (lookup tools), `Maps__Skills__Enabled=false` (skills).
  On the build host the nightly tables and the lookup index have their own off switches
  ([tools/tablegen/README.md](tools/tablegen/README.md), "Off switches").
- **Rollback:** keep the previous image loaded and the previous compose file beside the current one. Rolling back is
  the same `up -d` with the old image, after the same table preflight. A format change has its own rollback rules in
  [deploy/DEPLOY-CHECKLIST.md](deploy/DEPLOY-CHECKLIST.md).
- **Counters:** the only state the container writes is `Usage__StateFile`. Back it up if you care about the public
  figures; nothing else in the container needs a backup.

## Tests

```bash
dotnet test MudMaps.slnx -c Release --filter "Category!=InternalRepos"   # both .NET test projects, no clones needed
FROZEN=/mnt/mudmaps/frozen-repos                                         # built once, see below
MUDMAPS_REPOS_ROOT="$FROZEN" tools/test.sh                              # everything: all .NET tests and every Python suite
```

The tests in `Category=InternalRepos` read real clones of the mapped repositories at fixed commits: build that root
once with the commands in [docs/REBUILD.md](docs/REBUILD.md), step 2 (a full-content fetch of each pin in
`tools/frozen-repos/pins.txt`, then `tools/frozen-repos/build-frozen-root.sh`), or leave them out with
`--filter "Category!=InternalRepos"`. Tests in `Category=Network` fetch public packages.

On a plain clone (with the frozen root, without the reference host's layout), a full `tools/test.sh` run skips 65
tests. That is expected:

- .NET, 9: the `LaunchCheckTests`, which run only with `MUDMAPS_LAUNCH_CHECK=1`.
- `tools/tablegen`, 51: 33 need the reference layout's `/mnt/mudmaps/tmp` (5 of them accept another folder in
  `MUDMAPS_FIXTURE_BASE`), 12 need `MUDMAPS_SANDBOX_GENERATOR` set to a published generator folder, 3 need
  `MM_A2_DOTNET=1`, and 3 need the internal commit `beb655a` (below).
- `tools/build`, 5: 3 need `MM_A2_DOTNET=1`, 1 needs `MM_A34_DOCKER=1` with `MM_A34_IMAGE` and `MM_A34_TABLES`, and 1
  needs the reference host's checkout at `/mnt/mudmaps/repos/mud-maps` (or `MUDMAPS_REAL_REPO`).

Three
tests in `tools/tablegen/test_units.py` (`OptionBUnitTests`: the two `..._beb655a_s_...` tests and
`test_the_only_new_non_test_files_under_tablegen`) compare with the internal commit `beb655a`, which is not in this
repository's published history: they skip when that commit is not in your clone, and fail instead under
`MUDMAPS_REQUIRE_SANDBOX=1`. Run the
tests with a plain absolute `HOME` (no `..`, link or world-writable folder on its path): the table code refuses other
paths by design.

Two Server tests time a parser against hostile input (`HostileSourceTests`, `single-line.cs` and `deep-ternary.cs`)
and fail on a machine busy enough to slow them past their limit. If only those two fail, run them alone before you
suspect the code:
`dotnet test tests/MudMaps.Server.Tests -c Release --no-build --filter "FullyQualifiedName~HostileSourceTests"`.

## Rebuilding from nothing

If every server and copy is gone, [docs/REBUILD.md](docs/REBUILD.md) is the ordered list: what you must still have,
each step with the output to expect, and what this repository cannot bring back.

## Contributing, security, license

- **Contributing:** issues and pull requests are welcome. Keep changes small, run `dotnet test` and `tools/test.sh`
  before you open a pull request, and say in the description what you ran. A change under `src/MudMaps.Tables` or
  `src/MudMaps.TableGen` changes the table format hash and needs a new pin record (`table_version.py` tells you).
  Host-specific values (addresses, paths, names) belong in configuration, never in the repository.
- **Security:** please do not put details of a vulnerability in a public issue. Open an issue that only asks for a
  private contact, and a maintainer will reach you.
- **License:** [MIT](LICENSE).
