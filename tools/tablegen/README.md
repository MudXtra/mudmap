# The nightly component tables

`mudmaps-tablegen.timer` starts `mudmaps-tablegen.service` at 03:30 America/Chicago. The service runs `driver.py`, which runs the published generator's one-shot commands until the tables settle, then writes the index. These are user units on the build host and are not part of `internal-repos-refresh`.

## Layout: one folder per table format version (DESIGN-r2 §2.1, §4 must 3, §12.2, §13.0)

- The table identity is `1/v<N>`: the schema and the declared format version from the pin (below). Every set lives in its own folder, `<root>/t1-v<N>/` (the build's `IdentityDir`).
- The generator's `--out` must be an absolute path whose final name is the generator's own `IdentityDir`. It is opened component by component from `/` without following a link. Every component must be owned by root or this user and not be writable by other; there is no sticky exception. A component may be writable by its group only when that group is this process's own private group: its gid is the process's primary gid, the group lists no members, and no other user has it as primary group (§13.0 as amended at integration); a group-writable component must carry no POSIX ACL (access or default), and no component may carry another ACL model (NFSv4, richacl) (security review of 6e009bb, must 1); and the account sources must be the verified set (security review of 6e009bb, must 2): `nsswitch.conf` lists only `files` and `systemd` for passwd, group and initgroups; `/etc/passwd` and `/etc/group` are read directly and in full; for `systemd`, the gid is below 60001, the userdb drop-in folders (`/etc/userdb`, `/run/userdb`, `/run/host/userdb`, `/usr/local/lib/userdb`, `/usr/lib/userdb`) and `/var/lib/systemd/home` are absent or empty, and `/run/systemd/userdb/` holds only `io.systemd.DynamicUser`, `io.systemd.Multiplexer` or `io.systemd.NameServiceSwitch`; otherwise the component is refused. So the build host's `/mnt/mudmaps` and `/mnt/mudmaps/state` (`mudmaps:mudmaps 775`, group `mudmaps` with no members and no other user's primary group) pass as they are. The folder itself must be owned by this user and not writable by group or other (no exception). Otherwise the generator exits 3 and writes nothing. Every write after that goes through the open folder: `openat(O_EXCL)` temporary, `fsync`, `renameat`, `fsync` of the folder, `unlinkat`, the lock through `openat`, and enumeration through `/proc/self/fd/<fd>`. No path string is resolved again.
- The server is configured with `<root>` (`Maps:Components:TableDirectory`, unchanged on the production host). It appends its own `t1-v<N>`, opens both through handles under the same mode rule (the owner rule is waived on the server, whose mount shows mapped uids), and never opens another version's folder or the flat set. A missing folder gives the tools' not-ready answer.
- Create a new folder with an explicit mode: `install -d -m 0755 -o mudmaps <root>/t1-v<N>` (not group- or other-writable; world read stays, because the production host's container user reads the mount as "other").
- Trust model (§13.0): these checks protect against other UIDs, accidental links and operator mistakes, not against a hostile process running as `mudmaps`.

**Never delete or replace** (§13.2): `<root>/.tablegen-driver.lock`. The live driver at 28981e2 holds it for its whole run and never unlinks it; the next unit locks the same inode through `--exclusive-with`. The live unit is never edited to remove it.

## Files

| File | What it is |
|---|---|
| `driver.py` | One run: off switch, directory check and lock, generator sha256 check (A1), passes, one retry each, then `index` |
| `mudmaps-tablegen.service`, `.timer` | The user unit and timer (security review U-1, U-3, U-7) |
| `mudmaps-tablegen-next.service`, `.timer` | The next unit, used only while a new format version is built beside the live one (below); 03:00, `Persistent=false` |
| `legacy/driver-28981e2.py` | 28981e2's own `driver.py` (blob `9b52c1a3`), for the coexistence test only; never installed from here |
| `test_exclusive.py`, `test_coexistence.py`, `test_units.py` | `python3 -I tools/tablegen/<file>`: the shared lock and end-of-run recheck; the legacy driver on a root holding `t1-v2/`; the unit diff |
| `publish.sh` | The generator's mode script. It runs only under `tools/build-entry.sh` (below) and refuses to run from a checkout. It publishes `OUT/generator-<commit>.d/` with `gen/` (the executable tree and its `SHA256SUMS`), `gen.sha256`, `PROVENANCE` and `BUILD_ENV` |
| `test_driver.py` | `python3 -I tools/tablegen/test_driver.py` |
| `driver-loader.py` | B7: the one-line loader each unit's `ExecStart` carries as `python3 -I -c '<text>' <driver> <DRIVER-SHA256> …`; checks the driver's bytes against the unit's hash and runs exactly those bytes |
| `q6-copy.py`, `tablegen-preflight.sh` | The Q6 preflight's input copy and entry; never installed, always copied by the Q6 command and checked against literal anchors (`deploy/DEPLOY-CHECKLIST.md` section F) |
| `q6-runbook.sh` | The operator's helper after a Q6 run: `q6_watch`, `q6_end_check`, `q6_cleanup` (documentation code, never installed) |
| `ancestor-allowance-cases.json` | Test data: the allowance's cases, run by `test_ancestor_rule.py` and the C# `TableDirectoryHandleAllowanceTests` |
| `test_loader.py`, `test_sandbox.py`, `test_q6.py` | `python3 -I tools/tablegen/<file>`: the loader (T-L); the real sandbox lines, Q6 on fixtures, traces (T-S, T-L5, T-L6, T-Q0, T-Q4, T-G); Q6's decisions, the runbook helper (mocked) |
| `../build-entry.sh` | The build entry: the export blob by blob, the build, the detector, and publication (below) |
| `../build/commit_publish.py`, `../build/verify-published.sh` | The single commit point (`renameat2(RENAME_NOREPLACE)`, exit 5 on a failed `fsync(OUT)`) and the inspection command |
| `../build/imports_check.py`, `../build/expected-projects.txt` | The advisory import detector and command-line check, and the committed list of evaluated projects |
| `../build/test_*.py` | `python3 -I tools/build/test_build_entry.py`, `test_commit_publish.py`, `test_imports_check.py` (`MM_A2_DOTNET=1` adds the real-binlog tests) |

## Install (the reviewed deploy step, not done here)

1. Publish the generator with the build entry below (`MM_MODE=publish-generator`, `MM_OUT=/mnt/mudmaps/tools/mudmaps-tablegen`, `MM_COMMIT=<the merge commit>`), then copy that commit's `driver.py` beside the generator folder, make it non-writable (`chmod a-w`), and record its sha256 with the unit's, the timer's and the generator's (U-8).
2. In `mudmaps-tablegen.service`, set `--generator <OUT>/generator-<commit>.d/gen` and `--generator-sha256 <the content of generator-<commit>.d/gen.sha256>` in `ExecStart=`, and set the table directory in `ExecStart=`, `BindPaths=` and `ReadWritePaths=`.
3. Create the table directory, owned by mudmaps, with no link on its path.
4. Install the two unit files, make them non-writable, and record their sha256 with the generator's and `driver.py`'s (U-8).
5. Enable the timer.

## The build entry (the only supported way to publish the generator or build the image)

`tools/tablegen/publish.sh` and `deploy/build-image.sh` run only under `tools/build-entry.sh`, and `build-entry.sh` runs only through this fixed sequence. Run it in a new `bash` started for it (its first word is `exec`, so it replaces that shell). Set `MM_COMMIT` to the full reviewed commit id from RESULT.md, `MM_MODE` to `publish-generator`, `build-image` or `verify-published`, and `MM_OUT` to an existing output folder with no link on its path (for `verify-published`, the published folder itself). Nothing else may be changed. The same text appears in `tools/tablegen/README.md`, in `deploy/README.md` and in every deploy packet. `tools/build/test_build_entry.py` checks that both READMEs hold the same text, and runs it.

<!-- entry-sequence:begin -->
```bash
exec env -i PATH=/usr/bin:/bin LC_ALL=C GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null GIT_ATTR_NOSYSTEM=1 GIT_NO_REPLACE_OBJECTS=1 \
  MM_REPO=/mnt/mudmaps/repos/mud-maps \
  MM_COMMIT=0000000000000000000000000000000000000000 \
  MM_MODE=publish-generator \
  MM_OUT=/mnt/mudmaps/tools/mudmaps-tablegen \
  bash -euo pipefail -c '
s=$(mktemp -d); export HOME="$s"; gone() { chmod -R u+w "$s"; rm -rf "$s"; }; trap gone EXIT
repo=$MM_REPO c=$MM_COMMIT
[[ "$c" =~ ^[0-9a-f]{40}$ ]]
[[ "$repo" == /* && "$(realpath -e "$repo")" == "$repo" ]]
[[ -d "$repo/.git" && ! -L "$repo/.git" ]]
g() { git --no-replace-objects -C "$repo" "$@"; }
[[ "$(g cat-file -t "$c")" == commit ]]
want=$(g rev-parse --verify "$c:tools/build-entry.sh")
[[ "$(g ls-tree "$c" tools/build-entry.sh | cut -c1-6)" =~ ^100(644|755)$ ]]
g cat-file blob "$want" > "$s/entry.sh"
[[ "$(g hash-object --no-filters "$s/entry.sh")" == "$want" ]]
chmod 0500 "$s/entry.sh"; chmod 0500 "$s"
exec bash -euo pipefail "$s/entry.sh" --repo "$repo" --commit "$c" --mode "$MM_MODE" --out "$MM_OUT"
'
```
<!-- entry-sequence:end -->

What it does:
- Only host `git`, `bash`, `realpath`, `cut`, `mktemp` and `chmod` run before control passes to `entry.sh`. A refusal before the `exec` removes its folder (the trap); after the `exec`, `entry.sh` removes it. `entry.sh` is written from the commit's blob of `tools/build-entry.sh`, and its blob id is checked before `exec`. No working-copy file is read or run.
- Every git call runs under `env -i` with replacement objects off, no system or global config and no system attributes. No `GIT_DIR`, `GIT_OBJECT_DIRECTORY`, alternates or other `GIT_*` variable is inherited. `cat-file` and `hash-object --no-filters` apply no attributes or filters.
- `entry.sh` exports the commit blob by blob into a fresh scratch folder, checking every blob id, the mode and name grammar, and the exact file set, then makes the export read-only. Only after that does it run the export's own mode script.
- The build runs under `env -i` with the SDK named in `deploy/build-toolchain.txt`, bound by a scratch `global.json` (`rollForward: disable`), and a fresh scratch `NUGET_PACKAGES`. It does one `restore --locked-mode`, then `publish --no-restore`, each with a binlog. Obj and bin go to scratch.
- The import detector (`tools/build/imports_check.py`) replays every binlog, checks the executed restore and publish command lines, and checks every `Importing project` record against the allowed roots. It is advisory: it fails the build when it *finds* a disallowed path.
- The result is staged in scratch, copied into `OUT/.incoming-<random>/` (copy, fsync, sha256 verify), and committed with one `renameat2(RENAME_NOREPLACE)` to its final name, followed by `fsync(OUT)`.

**What is guaranteed, and what is assumed.** Under this sequence, every repository file the build can read from the source tree is a blob of the reviewed commit, verified by object id with replacement objects off. No working-copy, ignored or untracked file exists in the export. The build runs with `env -i`, the bound SDK and a fresh locked package folder. Outputs are published only whole. That the reviewed commit's project files and the toolchain (the SDK, the locked packages, the host tools) do not import or read inputs outside the export, the SDK and the locked packages is a tested trust assumption. It does not establish that no outside input is read. The import detector is a detector, not a guarantee. Any change to a `*.csproj`, `*.props`, `*.targets` or `Directory.*` file is a must-read for the reviewer. Scope: operator and repository-state mistakes, not a hostile process running as the same user (DESIGN-r2 §13.0).

**Exit codes and the publication contract.**

| Exit | State | What to do |
|---|---|---|
| 0 | Published and durable | Use the final name |
| 1 | Refused or failed before the rename. There is no new final name, and `OUT` is otherwise unchanged. A `.incoming-*` folder left by a kill is harmless; delete it by hand. | Fix the cause and run again |
| 5 | `published, durability uncertain: <final name>`. The rename succeeded and `fsync(OUT)` failed. | Run the sequence with `MM_MODE=verify-published` and `MM_OUT=<OUT>/<final name>` (it runs `tools/build/verify-published.sh` from a verified export). If that passes, the result is published. If it fails, or the name is absent after a crash, record the state in the deploy evidence and build again under a new name: `MM_MODE=publish-generator:r2` (or `build-image:r2`) publishes `<name>.r2`. Never delete, replace or reuse a name that may have been consumed. A re-run of the same commit is refused because the name exists. |

## The next unit (a format version change, §5, §6, §13.3)

`mudmaps-tablegen-next.service` is the live unit with only these lines changed (`test_units.py` enforces it): `Description`; in `ExecStart`, the driver from the new commit, `--tables <root>/t1-v<N>`, the new `--generator` and `--generator-sha256`, and `--exclusive-with <root>`; `BindPaths=` and `ReadWritePaths=` naming `<root>/t1-v<N>`; and an added `BindReadOnlyPaths=<root>`, so the root is read-only and only the new folder is writable. Its timer starts it at 03:00 with `Persistent=false`: a missed night is not caught up at boot, and the 25-minute cap ends it before the live unit's 03:30. It is never started by hand. Any start of either unit during the other's run exits 3 through the shared lock.

At install, before relying on the exclusion (§13.2, §14.3 should 3), record:
- the host's `stat -c '%d:%i' <root>/.tablegen-driver.lock`, and the `shared lock ... held: dev:inode` line from the next unit's first nightly run in its journal;
- the legacy unit's view of the same lock, through a `systemd-run --user --wait -p` probe that copies the legacy unit's exact `BindPaths=`, `TemporaryFileSystem=` and `ProtectSystem=`, with a comparison of its properties to `systemctl --user show mudmaps-tablegen.service`;
- `flock -n <root>/.tablegen-driver.lock true` reporting busy on the host while the next unit runs, timestamped between its journal start and end lines;
- `systemd-analyze security` for the next unit and a probe from inside it showing `<root>` read-only and `<root>/t1-v<N>` writable;
- `systemctl --user list-timers --all` and `systemctl list-timers --all`, with `RandomizedDelaySec`, `AccuracySec`, `Persistent` and the last and next elapse; the refresh unit's `TimeoutStartSec` and its last 14 run durations. If any job is scheduled between 02:55 and 03:30, choose and record another slot before enabling the timer;
- `stat -c '%U %G %a'` of every component of `<root>/t1-v<N>` (§13.0 as amended): each must be root's or mudmaps's and not other-writable; a group-writable one must be in group `mudmaps` with no ACL (`getfacl -p` shows only `user::`, `group::`, `other::`), with `getent group mudmaps` listing no members, `getent passwd | awk -F: '$4==1000'` showing only mudmaps, and the account-source evidence of DEPLOY-CHECKLIST §C item 2; `<root>/t1-v<N>` itself not group-writable;
- the sha256 of `driver.py` (both), both units, both timers, and both generators' `SHA256SUMS` (U-8).

The first real 03:00 run is recorded. No migration date is promised. The deploy steps are in `deploy/DEPLOY-CHECKLIST.md`.

## Option B (owner decision 2026-12-11): the allowance on `/`, the driver's fingerprint, and Q6

Inside the table units' sandbox the real `/` shows the overflow uid as its owner. `driver.open_strict` and the generator's `TableDirectoryHandle.Open(path, ownerRule: true)` accept it only on the first component, and only when the process is in a single-uid user namespace of this user whose `/` is mounted read-only (A1 to A4; x86-64 only); the journal then shows `ancestor rule: / is owned by the overflow uid …`. The real folders are checked by the Q6 preflight (`deploy/DEPLOY-CHECKLIST.md` section F), at install, before a first night, and after any change named below.

> **Not checked at a nightly start (option B).** Inside the table units' sandbox the driver and the generator cannot see the real folders above the table directory and the tools directory: `/mnt`, `/mnt/mudmaps`, `/mnt/mudmaps/state` and `/mnt/mudmaps/tools` are systemd's empty stand-ins there, and the real `/` shows its owner as the overflow uid. So five real things are not checked at a nightly start: the owner of `/`, and the owner, mode, POSIX ACL and link status of those four folders; nor the account and group configuration they rely on. Still checked at every start, inside the namespace: the mode and ACL of `/`, the table folders themselves, the driver's bytes, the generator's files (at the moment of its check) and the lock. The five are checked only when the Q6 preflight runs: at install, before a first night, and whenever someone runs it again. Whoever changes one of those folders, their owner or group, or anything that can write them (for example a network share that exposes them), must run Q6 against each installed table unit afterwards. If it ends in `Q6 FAILED`, disable the table timers (`systemctl --user disable --now mudmaps-tablegen.timer mudmaps-tablegen-next.timer`) and confirm with `systemctl --user is-enabled`. Nothing disables them automatically. The allowance alone does not replace a per-start check of the real ancestors; that limit was reviewed and accepted.

> **What the driver's fingerprint does not cover.** At every start the unit checks the driver's bytes against a sha256 written in the unit file and runs exactly the bytes it checked, read once; a replacement with identical bytes passes, by design. It does not protect the unit file, which lives in `~/.config/systemd/user`: anything that runs as the tables user can change the unit and the user manager's environment, and the next start runs whatever the loaded unit names. Q6 does not check the manager's environment. The Python interpreter and its standard library are trusted; the driver imports nothing else. **The generator has a check-to-use gap, accepted on review:** during a run, a writer of the tools folder can replace the generator after its check, and that code runs with the table unit's powers (its network access, write access to its table folder, and the shared lock). The same holds, more narrowly, for the generator Q6 starts for `--check-out`. Keep the tools folder and the table root writable by the tables user alone. The fingerprint decides which driver runs, not what the tables say.

## Off switches (A7)

- `systemctl --user disable --now mudmaps-tablegen.timer`
- `touch <table directory>/.tablegen-off`. The next run logs `off:`, exits 0 and writes nothing. Delete the file to turn the job back on.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Settled and indexed, or off |
| 2 | The generator check failed; no child started |
| 3 | Another run holds the directory; or, with `--exclusive-with`, the shared lock is busy, missing, not a regular file owned by this user with mode 0600 and one link, or was replaced after it was locked (no index is written) |
| 4 | The table directory was refused; or its name no longer held the directory the run wrote at the end of the run ("published path moved", §13.0) |
| 10 | Indexed, but some libraries are left for the next night (listed in the journal) |
| 11 | Not settled, so no index was written; the served index stays |

A library that was being built when a run was killed is skipped on the next run. If it stops a run again, it is skipped for twice as many runs, up to 8 (`.tablegen-driver.skip`).
# Table format pin

`src/MudMaps.Tables/table-version.txt` is append-only history. Append `version N code <sha256>` for a table-format change, or `same-format N code <sha256> <one-line reason>` only for changes that cannot alter table meaning (lookup-only code, comments or whitespace). Never edit or remove an existing line; a removed or changed history line is invalid. The guard prints warnings when a same-format claim changes table-meaning files; when uncertain, bump the version.

Run `python3 tools/tablegen/table_version.py check` on a clean tree. It also reviews the committed history (DESIGN-r2 §2.7): against the commit where the previous pin record took effect (first-parent line), it lists every changed covered path and warns `same-format claimed over table-meaning file <path>` (the lock files and `NuGet*` included) and when the pin is not an append. The build entry runs the same review (`review --repo --commit`) from the export against the repository and keeps it with the artifact in `build-evidence/`, beside every binlog and the executed restore and publish argument lists the detector checked exactly. Tests may use `check --dev` to bypass only the strict clean-tree requirement; the source hash is still checked. `print` emits the current identity (`1/vN`).
