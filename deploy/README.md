# Deploy files

| File | What it is |
|---|---|
| `build-image.sh` | The image's mode script. It runs only under `tools/build-entry.sh` (below) and refuses to run from a checkout. It publishes `MudMaps.City`, `MudMaps.Stars` and `MudMaps.Server` (one locked restore and one `--no-restore` publish each, with binlogs), runs `docker build` on the staged context only after the import detector passes, and publishes `OUT/<sha12>-g0.9.108/`: the image tar, `IMAGE_ID`, `COMMIT`, `SHA256SUMS`, `TABLES_IDENTITY`, `BUILD_ENV`, the logs and `FILES.sha256` |
| `build-toolchain.txt` | The dotnet root and the SDK version that every build uses |
| `Dockerfile`, `compose.yaml`, `graphify/` | The image and its service |
| `preflight-tables.sh` | The table preflight before every swap, rollback included: the image's own strict `--check-tables`, by recorded image ID, as the compose user, on the compose mount, `--read-only --network none`; `--legacy` only for the 28981e2805b9 image (DESIGN-r2 §12.3) |
| `DEPLOY-CHECKLIST.md` | The table steps of a deploy: every swap, a format version change, and the migration from the flat set |

`IMAGE_ID` and the tar's sha256 are taken from RESULT.md as the build verification recorded them, not from the adjacent `SHA256SUMS` alone (DESIGN-r2 §13.4).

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
