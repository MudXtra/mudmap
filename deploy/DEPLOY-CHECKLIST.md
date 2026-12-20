# Deploy checklist: the component tables

The table steps of a deploy (DESIGN-r2 §5, §6 and §7, as amended by §12.3, §13.3 and §14.3). Everything here is a reviewed hand step; nothing in this repository runs it. Values in `<…>` come from the build's RESULT.md and the deploy record, never from a tag or an adjacent file alone.

**The build's guarantee, and its limit.** Under the entry sequence (`deploy/README.md`), every repository file the build can read from the source tree is a blob of the reviewed commit. That the reviewed commit's project files and the toolchain do not import or read inputs outside the export, the SDK and the locked packages is a tested trust assumption. It does not establish that no outside input is read. The import detector is a detector, not a guarantee.

## A. Before every swap, rollback included (§7, §12.3, §13.4)

On the production host:

1. **Bind the image.**
   1. `sha256sum` the tar and compare it with the value in the deploy record (taken from RESULT.md; the adjacent `SHA256SUMS` is a convenience copy).
      If the production host has no `zstd`, decompress on the build host (`zstd -dk`), compare the `.tar.zst`'s sha256 there, copy the `.tar` over and compare its sha256 (from the record) on the production host.
   2. `docker load` (on the production host: `docker load -i <the .tar>`).
   3. `docker image inspect <IMAGE_ID>` must exist, and its RepoTags must include the artifact's tag.
2. **No swap from 03:00 to 04:30 CST** (the next unit at 03:00, the live unit at 03:30, and the hourly internal-repos-refresh, which also starts at 03:00 and 04:00).
3. **Preflight the new image**, within 5 minutes of `up -d` (`<host table root>` is the host side of the compose tables mount, `MUDMAPS_TABLES_DIR`, never the container's `/data/tables`):
   `deploy/preflight-tables.sh --image <IMAGE_ID> --recorded-id <file holding the recorded IMAGE_ID> --tables <host table root>`
   - It runs the image's own `--check-identity`, then `--check-tables` against `<root>/<its own t1-v<N>>`, as `1654:1654`, on the compose mount, `--read-only --network none`.
   - It passes only when the index and every entry pass: every manifest repository's file and the version entries each names, exact size and sha256 per entry, no duplicate or unknown entry, the identity equal to the image's own, `generatedAt` no older than 26 h and no more than 5 minutes ahead. A partial night (driver exit 10) fails it: no swap until a complete night.
   - A torn snapshot (an index replaced mid-check, or a file changed while read) is retried inside the check, 3 times, 30 s apart. Anything else fails at once.
4. **Preflight the rollback image** the same way. During the migration only, the rollback image is `28981e2805b9`, which has no check mode:
   `deploy/preflight-tables.sh --legacy --image sha256:0a81aaafd0f234877d344ef48c0c8f2cc943e12e2499839440223604fe3adf41 --checker <format-2 IMAGE_ID (image M)> --checker-recorded-id <file> --tables <host table root>`
   Residual: the legacy check is the new code's strict reader with the old identity, not the old binary. The `--checker` must be a format-2 image (image `M`, `1/v2`): a format-3 image or later cannot read the old table shape, so it is never the legacy checker.

   Then, just before the swap, **record the running server's baseline**: health (`components`, `componentsStale`, `componentsFreshnessUnknown`) and the rows of `list_components` called with no argument (one row per repository: release, state, `STALE`). This is a record, not a gate. The swap replaces the running server, so the running server's own state never blocks it. The rollback image is usable when its preflight passes.
5. **Swap by ID.** First the frame-header check before `up -d` (section E). Set the compose `image:` to the image ID. If compose on the production host does not accept an ID reference, use the tag, and after `up -d` check that `docker inspect mudmaps --format '{{.Image}}'` equals `IMAGE_ID`; restore the old ID at once if not (rollback: section E, "Rollback"). Verify the ID before `up -d` and again after it.
6. **After `up -d`**, within 2 minutes, read health and call `list_components` with no argument. The swap stands unless one of these holds; any one of them restores the old ID at once:
   - health does not answer, `components` is `off`, or `components` is still `loading` after 2 minutes (health's `ready` is the map's, not the tables'; it is not part of this step);
   - `list_components` does not answer successfully, or its answer does not have exactly one row for every repository of the manifest (today 13: the step 4 baseline has the same list);
   - a library row reads `failed`, `loading`, `partial` or `no table`;
   - a library row that read `ready` in the step 4 baseline at the same release does not read `ready` now;
   - a row is marked `STALE` that was not marked in the step 4 baseline.

   **Known states are exempt, and only they.** A known state is one repository's row, named in the deploy record before the swap: the repository, its release, and the state word and `STALE` mark its row is expected to show. The verifier takes them from its verification of the same table folder (the table file's `state` and `problems`, quoted in the deploy record; the row does not show the problem line, so it is not matched). A row that shows exactly its known state is exempt from the last three bullets; a row that differs from it in release, state or mark is not. A known state is never decided after the swap. `components` reading `partial` (or `failed`) and `componentsStale` above zero do not block by themselves; they are recorded with the rows. The preflight's freshness pass is not a Ready claim. Then the frame-header check after `up -d` (section E); it applies after every `up -d`, rollbacks included.
7. **Clock evidence.** Record `timedatectl` on the build host and on the production host (the 5-minute future allowance assumes NTP on both).

Concurrent publication between the preflight and the swap is a residual, covered by the post-swap health check and the rollback.

## B. A deploy with the same format version

Nothing on the build host for the tables. Section A only (its steps 5 and 6 include section E's frame-header checks).

When the image and the installed generator differ in their recorded SDK or runtime (`BUILD_ENV`, `PROVENANCE`), first repeat the cross-read on the build host: write a fixture table set with the installed generator and read it with the new image's `--check-tables`.

## C. Changing the format version (steady state, §5 as amended by §13.3)

From `v<N>` (live) to `v<N+1>`, after a reviewed commit that appends a `version N+1` pin line:

1. Publish the generator with the entry sequence (`MM_MODE=publish-generator`) from the reviewed commit. Install that commit's `driver.py` as `driver-<commit>.py` beside it, non-writable.
2. `install -d -m 0755 -o mudmaps <root>/t1-v<N+1>`. Record `stat -c '%U %G %a'` and `getfacl -p` of every component (§13.0 as amended: root's or mudmaps's, not other-writable; group-writable only in mudmaps's private group and with no ACL beyond `user::`, `group::` and `other::`; so also record `getent group mudmaps` (no members), `getent passwd | awk -F: '$4==1000'` (mudmaps only), `grep -E '^(passwd|group|initgroups):' /etc/nsswitch.conf`, `ls -A /etc/userdb /run/userdb /run/host/userdb /usr/local/lib/userdb /usr/lib/userdb /var/lib/systemd/home` (absent or empty) and `ls -A /run/systemd/userdb`). The new folder itself is 0755.
3. Install `mudmaps-tablegen-next.service` and `.timer` with the new commit, generator, sha256 and folder. Gather the install evidence listed in `tools/tablegen/README.md` ("The next unit"), then enable the timer. Never start the unit by hand.
4. Wait for the first 03:00 run: exit 0, and `t1-v<N+1>/index.json` carries `1/v<N+1>`. Record the run (journal, the lock's `dev:inode` line, the host busy probe).
5. On a later day, section A for the new image, and for the rollback image (the previous image, `--check-tables` against `t1-v<N>`).
6. Swap (section A, steps 5 and 6).
7. **After acceptance:**
   1. repoint the live unit to the new folder, generator and driver (one reviewed edit; keep the old file as `mudmaps-tablegen.service.v<N>`);
   2. `systemctl --user disable --now mudmaps-tablegen-next.timer`;
   3. remove the next unit and timer.
   Rollback after this step: restore the `.v<N>` unit and swap back. `t1-v<N>` was last refreshed the night before; the preflight's 26-hour rule says whether one run of the restored unit is needed first.
8. Delete `t1-v<N>/` in a reviewed hand step once its rollback image is retired, or leave it.

## D. First install of the table root

1. As the tables user: `install -d -m 0755 <root>` and `install -d -m 0755 <root>/t1-v<N>` (`N` from `python3 -I tools/tablegen/table_version.py print`). Record the ancestor evidence of section C step 2 for every component of `<root>`.
2. The shared lock `<root>/.tablegen-driver.lock` is a regular file owned by the tables user, mode `0600`, one link. The driver creates it at its first run; if Q6 runs before any run, create it first: `install -m 0600 /dev/null <root>/.tablegen-driver.lock`. Never delete or replace it.
3. Publish the generator and install the driver (section C step 1), install the live unit and timer (`tools/tablegen/README.md`, "Install"), run Q6 (section F), then enable the timer.
4. On the production host, mount `<root>` read-only and set `MUDMAPS_TABLES_DIR` to it in the compose `.env`.

## E. The frame header (compose, not the image)

- The CSP `frame-ancestors` list comes from the container's environment (`Maps__FrameAncestors__<n>` in `deploy/compose.yaml`, filled from `MUDMAPS_FRAME_ANCESTOR` in `.env`), not from the image. A new image under an old compose file still sends the old header. Empty or unset means `'self'` only; a value that is not an `https://` origin is dropped.
- Before `up -d`, on the production host: `grep -n FrameAncestors <stack-dir>/compose.yaml` and `grep -n MUDMAPS_FRAME_ANCESTOR <stack-dir>/.env` show the origin you expect.
- After `up -d`: `curl -sSI https://<site>/space/ | grep -i '^content-security-policy'` shows `frame-ancestors 'self' <origin>;` (or `frame-ancestors 'self';`).
- **Stop handling.** If the check before `up -d` shows anything unexpected, correct the environment first. If the check after `up -d` shows no `content-security-policy` line or the wrong list, change only the compose `image:` line back (rollback) and keep the corrected environment.
- In the repository, `PublicNameAbsenceServerTests.No_public_answer_names_it_under_the_compose_configuration` reads this compose file's environment block and checks every tested answer under it. It checks the file, not a host's copy.

## F. Option B (owner decision 2026-12-11): the Q6 preflight, and what a nightly start does not check

The table units run in a user namespace that maps only `mudmaps`, so the real `/` shows its owner as the overflow uid. The driver and the generator accept `/` there only under the allowance of DESIGN-B §1 (a single-uid map of this user, `/` owned by the overflow uid and mounted read-only, uid = euid and gid = egid, x86-64). Each unit's `ExecStart` runs the driver through the loader (`tools/tablegen/driver-loader.py`), which checks the driver's bytes against `DRIVER-SHA256` in the unit file and runs exactly those bytes. The real folders are checked only by Q6, below.

### F.1 Not checked at a nightly start (B4)

> **Not checked at a nightly start (option B).** Inside the table units' sandbox the driver and the generator cannot see the real folders above the table directory and the tools directory: `/mnt`, `/mnt/mudmaps`, `/mnt/mudmaps/state` and `/mnt/mudmaps/tools` are systemd's empty stand-ins there, and the real `/` shows its owner as the overflow uid. So five real things are not checked at a nightly start: the owner of `/`, and the owner, mode, POSIX ACL and link status of those four folders; nor the account and group configuration they rely on. Still checked at every start, inside the namespace: the mode and ACL of `/`, the table folders themselves, the driver's bytes, the generator's files (at the moment of its check) and the lock. The five are checked only when the Q6 preflight runs: at install, before a first night, and whenever someone runs it again. Whoever changes one of those folders, their owner or group, or anything that can write them (for example a network share that exposes them), must run Q6 against each installed table unit afterwards. If it ends in `Q6 FAILED`, disable the table timers (`systemctl --user disable --now mudmaps-tablegen.timer mudmaps-tablegen-next.timer`) and confirm with `systemctl --user is-enabled`. Nothing disables them automatically. The allowance alone does not replace a per-start check of the real ancestors; that limit was reviewed and accepted.

### F.2 What the driver's fingerprint does not cover (B8)

> **What the driver's fingerprint does not cover.** At every start the unit checks the driver's bytes against a sha256 written in the unit file and runs exactly the bytes it checked, read once; a replacement with identical bytes passes, by design. It does not protect the unit file, which lives in `~/.config/systemd/user`: anything that runs as the tables user can change the unit and the user manager's environment, and the next start runs whatever the loaded unit names. Q6 does not check the manager's environment. The Python interpreter and its standard library are trusted; the driver imports nothing else. **The generator has a check-to-use gap, accepted on review:** during a run, a writer of the tools folder can replace the generator after its check, and that code runs with the table unit's powers (its network access, write access to its table folder, and the shared lock). The same holds, more narrowly, for the generator Q6 starts for `--check-out`. Keep the tools folder and the table root writable by the tables user alone. The fingerprint decides which driver runs, not what the tables say.

Observed at build (T-L6, 2026-12-11): before the driver's first statement, the loader's start-up opens only files under `/usr`, `/etc/python3.14` and `/proc/self`, plus exactly `/etc/ld.so.cache`, `/etc/localtime`, `/etc/ubuntu-fips`, `/proc/sys/crypto/fips_enabled` and `/proc/sys/vm/overcommit_memory` (root's, read-only in the sandbox), and the driver path. These are trusted with the interpreter.

### F.3 What Q6 shows, word for word

> "At the instant of the check, the user manager had loaded the installed unit from the file Q6 read, that file was byte-equal to the reviewed render, no drop-in or runtime property change was registered, no reload was pending, and its ExecStart was the reviewed command with no prefix flags. Q6 does not compare the manager's effective settings with the file: manager-wide defaults (`/etc/systemd/user.conf`, its drop-ins, `~/.config/systemd/user.conf`) and the manager's environment (`systemctl --user set-environment`) are not checked, and could change what a start does. Those are root's or `mudmaps`'s to change and fall under B8's trust in `mudmaps` on the build host."

- Q6's H1 and H2 observe the installed unit's sources only: the file, its drop-in list, its reload state and its parsed ExecStart (as `systemctl show` prints it, the argv joined by spaces). They do not observe its effective sandbox.
- Q6's sandbox half observes the transient unit `mm-q6-in-*` that H8 builds from the same reviewed lines, under the same manager, at that instant: its namespace, its binds' dev:ino, its read-only binds, `NoNewPrivs`, `CapBnd` and `Seccomp`, its inaccessible paths, and the allowance. These are not observations of the installed unit. The installed unit is the same lines only as far as H1 and H2 show, and is inferred to behave the same under B8's trust in root and `mudmaps`.
- `InaccessiblePaths` are not checked by Q6 on the installed unit beyond H1's byte equality of the file. The sandbox half reports, from inside the transient unit, that each such path is inaccessible there (`open` gives `EACCES` or `ENOENT`); that is an observation of the transient unit only.
- A pass is a dated observation of the objects Q6 saw. It does not establish what a later start will use.
- Q6's own code, and the generator's `--check-out` path, take no lock and write nothing. Against someone actively writing the tools folder while it runs, Q6 is not safe (F.2).
- **Required before deployment:** a passing Q6 for each installed table unit, its full output saved with its time, and the end check (F.6) clean. That evidence establishes the sources and the transient unit's behaviour, not the installed unit's effective sandbox.
- **The first nightly start** of the installed unit reports only the allowance line (its uid_map and the conditions matched), the driver's start lines, and the fingerprint check passing (by the absence of its refusal line). Compare **only those fields** with Q6's sandbox-half output after the first night. Agreement does not establish that the installed unit and Q6's transient unit are the same sandbox: not the binds, not the capability set, not seccomp, nor anything else. A difference is reported to the operator in charge before a second night, and the timers are disabled until it is understood.

### F.4 The Q6 command

Typed by hand as the tables user, between 08:00 and 21:00 America/Chicago, attended. Every `<…>` is a literal value from the reviewed result (the reviewer's own record, not a file someone else can edit): the commit, the six file anchors (`q6-copy.py`, `tablegen-preflight.sh`, `driver.py`, `driver-loader.py`, the two unit templates) and `gen.sha256`. The block below checks the next unit of a format change on the reference host's `t1-v2` migration. For the live unit as Part 3 or a first install sets it up, the last line of the body ends in `--unit mudmaps-tablegen.service --live-repointed --tables-dir t1-v<N> --started "$S"` instead (`t1-v3` for `1/v3`). `W` is the reviewed checkout of the commit; [docs/REBUILD.md](../docs/REBUILD.md) step 1 creates it at that path, and step 6d says where the anchors come from on a new host.

<!-- Q6-COMMAND-BEGIN -->
```
env -i PATH=/usr/bin:/bin HOME="$HOME" XDG_RUNTIME_DIR="$XDG_RUNTIME_DIR" LANG=C.UTF-8 /usr/bin/bash --noprofile --norc -c '
set -euo pipefail
S=$(TZ=America/Chicago /usr/bin/date "+%Y-%m-%d %H:%M:%S")
echo "Q6 start: $S America/Chicago"
h=${S:11:2}
if [[ ! $h =~ ^[0-9][0-9]$ ]] || (( 10#$h < 8 || 10#$h >= 21 )); then
  echo "Q6 FAILED: window: Q6 runs only between 08:00 and 21:00 America/Chicago"; exit 7
fi
B=$(/usr/bin/cat <<"BODY"
set -euo pipefail; umask 077; S=$1
W=/mnt/mudmaps/worktrees/mud-maps/tools/tablegen
Q=$(/usr/bin/mktemp -d "$XDG_RUNTIME_DIR/mm-q6.XXXXXX")
trap "/usr/bin/rm -rf -- \"\$Q\"" EXIT; trap "exit 143" TERM INT
/usr/bin/timeout 10 /usr/bin/dd if="$W/q6-copy.py" of="$Q/q6-copy.py" bs=4096 count=1 iflag=nofollow,nonblock status=none
echo "<Q6-COPY SHA256>  $Q/q6-copy.py" | /usr/bin/sha256sum --check --strict --quiet -
/usr/bin/chmod 0400 "$Q/q6-copy.py"
/usr/bin/timeout --kill-after=5 20 /usr/bin/python3 -I -S "$Q/q6-copy.py" "$W" "$Q" tablegen-preflight.sh driver.py driver-loader.py mudmaps-tablegen-next.service mudmaps-tablegen.service
/usr/bin/sha256sum --check --strict --quiet - <<SUMS
<PREFLIGHT SHA256>  $Q/tablegen-preflight.sh
<DRIVER SHA256>  $Q/driver.py
<LOADER SHA256>  $Q/driver-loader.py
<NEXT TEMPLATE SHA256>  $Q/mudmaps-tablegen-next.service
<LIVE TEMPLATE SHA256>  $Q/mudmaps-tablegen.service
SUMS
/usr/bin/bash --noprofile --norc "$Q/tablegen-preflight.sh" --private "$Q" --commit <C> --generator-sha256 <GEN SHA256> --unit mudmaps-tablegen-next.service --tables-dir t1-v2 --started "$S"
BODY
)
U=mm-q6-cmd-$(/usr/bin/od -An -N6 -tx1 /dev/urandom | /usr/bin/tr -d " \n")
exec /usr/bin/timeout --kill-after=10 600 /usr/bin/systemd-run --user --scope --collect --quiet --unit="$U" -- /usr/bin/bash --noprofile --norc -c "$B" q6 "$S"
'
```
<!-- Q6-COMMAND-END -->

- The gate is the first statement: outside 08:00 to 21:00 it prints the window line and exits 7, having read nothing. Outside the window, `env`, `bash` and `date` still run; they touch no worktree, state or unit.
- After the gate, everything runs in the scope `mm-q6-cmd-*` (bounded to 10 minutes) and the transient service `mm-q6-in-*` (`RuntimeMaxSec=600`, `--collect`). Outside any `mm-q6-*` unit, in the operator's terminal: `env -i`, the gate's `bash` and `date`, the outer `timeout`, and the `systemd-run --scope` client.
- A failed copy exits 6 (`Q6 FAILED: copy: …`), a failed anchor stops at `sha256sum`, every Q6 step refusal exits 5 (`Q6 FAILED: <step>: …`), and the private folder is removed on every exit.
- The last line of a pass begins `Q6 passed (an observation at <ISO time>; commit label <C>):` and repeats the start date and time.
- What the command trusts: `env`, `bash`, `date`, `cat`, `mktemp`, `rm`, `timeout`, `dd`, `sha256sum`, `chmod`, `python3`, `od`, `tr` and `systemd-run` under `/usr/bin` (root's), and the operator's own login. The private folder is the operator's own (same-uid trust).

### F.5 The watch (r3.4 G1)

The operator notes the start date and time Q6 prints first. Before the end check passes, stop the run (F.7), disable both table timers and report if any row holds (`q6_watch "<start>" "<now>"` in `tools/tablegen/q6-runbook.sh` prints `stop` for exactly these):

| Seen on the wall clock, before the end check passes | Why | Action |
|---|---|---|
| a date different from the start date | rollover, or a jump across midnight | stop, disable, report |
| a time later than 21:15 on the start date | past the 10-minute bound from the latest start (21:00) plus 5 minutes' slack | stop, disable, report |
| a time earlier than the start time on the start date | a backward step | stop, disable, report |
| more than 15 minutes after the start time on the start date | past the bound plus slack | stop, disable, report |
| none of the above | a normal run, 08:00 to 21:15 on the start date | none; run the end check at its end |

The rows catch a jump the operator sees. A jump into 02:55 to 04:30 and back between two looks is not caught. The design assumes the total forward displacement of the wall clock during a Q6 run is at most 5 minutes; arbitrary clock changes are outside it, and that limit is a deployment decision for the operator in charge. A process that cannot be ended (uninterruptible I/O, a manager that does not finish a stop) is the other stated limit; F.7 step D is the response.

### F.6 The end check

Only once the prompt has returned (if it has not, press Ctrl-C in that terminal; if it still does not return, close the terminal, run `q6_cleanup` and report):

```
source tools/tablegen/q6-runbook.sh   # in a new bash, from the reviewed commit's worktree
q6_end_check                          # clean: list-units exited 0 and listed no mm-q6-* unit, in any state
```

An empty unit list does not show that the processes outside the units are gone; the returned prompt shows that. For the report only, `pgrep -a -u "$(id -u)" -f -- 'mm-q6'` may be printed; it signals nothing and decides nothing.

### F.7 When the end check is not clean: `q6_cleanup`

`q6_cleanup` (in `tools/tablegen/q6-runbook.sh`): every `systemctl` call is a bounded client call (`timeout --kill-after=5 30`); no step signals a PID.

- **A.** `systemctl --user --no-block stop 'mm-q6-*'`, 15 s, the end check. Clean: done.
- **B.** `reset-failed 'mm-q6-*'` (informational: its status is reported, it does not decide), `--no-block kill --signal=KILL 'mm-q6-*'`, 15 s, the end check. Clean: done.
- **D.** Reached on any failure or timeout in A or B, or still not clean after B: `disable --now mudmaps-tablegen.timer mudmaps-tablegen-next.timer`, then `is-enabled` of both. The first line of the report is one of: `timers disabled and confirmed` (only when `is-enabled` exits 0 or 1 and prints exactly `disabled` twice), `timer disable returned but not confirmed` (anything else the manager answered), or `timer state unknown: the user manager did not answer; the next 03:30 start may still happen` (`is-enabled` timed out). Then every call with its exit status, output and whether it timed out, and the unit names of the last end check; then, never as a gate, `systemctl --user status --no-pager --lines=0 <name>` for each, bounded. Send the report to the operator in charge, who decides what follows (root, a reboot, or the owner). Nothing in the helper goes further.

### F.8 Part 3 under option B

The live unit's repoint fills four values: `driver-<C>.py`, `DRIVER-SHA256`, `generator-<C>.d/gen` and `--tables <root>/t1-v2`. Run Q6 with `--unit mudmaps-tablegen.service --live-repointed` against it before its first 03:30.
