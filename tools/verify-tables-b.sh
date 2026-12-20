#!/usr/bin/env bash
# The one command the verifier runs for the tables fix, option B (route ce499f3c4b847ae94416f2abdf3a759e).
#   tools/verify-tables-b.sh <log folder>
# Run it from a detached worktree of the commit under test (`git worktree add --detach <path> <commit>`), as mudmaps on
# main, outside 02:55 to 04:30 America/Chicago. It takes the shared test lock (/mnt/mudmaps/tmp/host-tests.lock)
# for the whole run, writes each step's raw output to <log folder>/<nn>-<step>.log, prints one line per step, and ends
# with exactly one last line: "TABLES-B VERIFY PASS <commit>" (exit 0) or "TABLES-B VERIFY FAIL <step>" (exit 1).
# That same last line is also the whole of <log folder>/RESULT.txt.
# It installs nothing, starts no table unit, takes no lock on the real table root and writes nothing under
# /mnt/mudmaps/state/mudmaps-tables; its scratch is <log folder>/scratch and /mnt/mudmaps/tmp/mm-sbx-* fixtures (removed).
set -uo pipefail
LOCK=/mnt/mudmaps/tmp/host-tests.lock
if [[ "${MM_VERIFY_LOCKED:-}" != 1 ]]; then
  [[ $# -eq 1 ]] || { echo "usage: tools/verify-tables-b.sh <log folder>"; echo "TABLES-B VERIFY FAIL usage"; exit 1; }
  exec env MM_VERIFY_LOCKED=1 flock "$LOCK" "$0" "$@"
fi
logs=$1
repo=$(cd "$(dirname "$0")/.." && pwd)
cd "$repo" || { echo "TABLES-B VERIFY FAIL setup"; exit 1; }
mkdir -p "$logs" && logs=$(cd "$logs" && pwd) || { echo "TABLES-B VERIFY FAIL setup"; exit 1; }
commit=$(git rev-parse HEAD)
export DOTNET_ROOT=/usr/lib/dotnet DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 PATH=/usr/bin:/bin
scratch=$logs/scratch
BASELINE=${MUDMAPS_BASELINE_GENERATOR:-/mnt/mudmaps/tools/mudmaps-tablegen/generator-beb655a4d1807c2c3ed2a9cb0154aa66d94ac655.d}
FROZEN=${MUDMAPS_REPOS_ROOT:-/mnt/mudmaps/tmp/frozen-repos}
n=0

step() {  # step <name> <command...>: runs it, logs it, prints one line; stops the run on failure
  local name=$1; shift
  n=$((n + 1))
  local log; log=$(printf '%s/%02d-%s.log' "$logs" "$n" "$name")
  local t0=$SECONDS
  { echo "\$ $*"; echo "# $(date -u +%FT%TZ) at $commit"; } > "$log"
  "$@" >> "$log" 2>&1
  local rc=$?
  echo "# exit $rc" >> "$log"
  printf '%-14s %s (%ss) %s\n' "$name" "$([[ $rc == 0 ]] && echo PASS || echo "FAIL exit $rc")" "$((SECONDS - t0))" "$log"
  if [[ $rc != 0 ]]; then echo "TABLES-B VERIFY FAIL $name" | tee "$logs/RESULT.txt"; exit 1; fi
}

window() {
  local hm; hm=$(TZ=America/Chicago date +%H%M)
  if (( 10#$hm >= 255 && 10#$hm < 430 )); then echo "inside 02:55 to 04:30 America/Chicago: not run"; return 1; fi
  echo "time $(TZ=America/Chicago date '+%F %T %Z')"
}

tree() {
  echo "HEAD $commit"; git status --porcelain=v1 --untracked-files=all
  [[ -z "$(git status --porcelain=v1 --untracked-files=all)" ]] || { echo "the worktree is not clean"; return 1; }
  echo "sdk $(dotnet --version)"; command -v dotnet
  git diff --stat beb655a4d1807c2c3ed2a9cb0154aa66d94ac655 HEAD
}

pin() { python3 -I tools/tablegen/table_version.py check; }

restore_locks() {
  # SDK 10.0.116 restores the implicit 10.0.16 packages into two lock files (seen on beb655a too); they are put back and
  # listed. Any other change to a tracked file fails the step.
  local changed; changed=$(git diff --name-only)
  [[ -z $changed ]] && return 0
  echo "restore changed: $changed"
  if grep -qv 'packages.lock.json$' <<< "$changed"; then echo "a tracked file other than a lock file changed"; return 1; fi
  git checkout -- $changed
}

build() { dotnet build MudMaps.slnx -c Release --disable-build-servers -m:1 -nologo && restore_locks; }

dotnet_suite() {
  dotnet test MudMaps.slnx -c Release --disable-build-servers -m:1 --no-build --filter 'Category!=InternalRepos' || return 1
  restore_locks
}

internal_repos() {
  [[ -d "$FROZEN" ]] || { echo "the frozen clone root $FROZEN is missing"; return 1; }
  MUDMAPS_REPOS_ROOT=$FROZEN dotnet test MudMaps.slnx -c Release --disable-build-servers -m:1 --no-build --filter 'Category=InternalRepos' || return 1
  restore_locks
}

python_suites() {
  # Every Python suite but test_sandbox.py (its own step). The option B suites (test_q6, test_loader, test_units,
  # test_ancestor_rule) fail instead of skipping under MUDMAPS_REQUIRE_SANDBOX=1; older suites' own skips are listed.
  local f rc=0 out
  for f in tools/tablegen/test_*.py tools/build/test_*.py; do
    [[ $f == tools/tablegen/test_sandbox.py ]] && continue
    echo "=== $f"
    # test_imports_check.py's real-binlog tests (MM_A2_DOTNET=1) restore with SDK 10.0.115, which is no longer installed
    # on main (the same at beb655a); they run without it here, as in the beb655a verification, and the reason is logged.
    local a2=1; [[ $f == tools/build/test_imports_check.py ]] && { a2=; echo "(without MM_A2_DOTNET: SDK 10.0.115 is not installed)"; }
    out=$(MUDMAPS_REQUIRE_SANDBOX=1 MM_A2_DOTNET=$a2 python3 -I "$f" 2>&1) || { echo "FAILED: $f"; rc=1; }
    printf '%s\n' "$out" | grep -E "^(Ran|OK|FAILED)|skipped" || true
    [[ $rc == 0 ]] || printf '%s\n' "$out" | tail -n 60
  done
  return $rc
}

publish() {
  rm -rf "$scratch/publish"; mkdir -p "$scratch/publish"
  # The README's entry sequence, verbatim except MM_REPO (this worktree's repository), MM_COMMIT and MM_OUT.
  python3 -I - "$repo" "$commit" "$scratch/publish" <<'PY' > "$scratch/entry.sh" || return 1
import re, sys, subprocess
repo, commit, out = sys.argv[1:]
text = open(f"{repo}/tools/tablegen/README.md").read()
seq = re.search(r"<!-- entry-sequence:begin -->\n```bash\n(.*?)```", text, re.S).group(1)
common = subprocess.run(["git", "-C", repo, "rev-parse", "--path-format=absolute", "--git-common-dir"], capture_output=True, text=True).stdout.strip()
seq = seq.replace("MM_REPO=/mnt/mudmaps/repos/mud-maps", f"MM_REPO={common[:-5] if common.endswith('/.git') else repo}")
seq = seq.replace("MM_COMMIT=" + "0" * 40, f"MM_COMMIT={commit}").replace("MM_OUT=/mnt/mudmaps/tools/mudmaps-tablegen", f"MM_OUT={out}")
print(seq)
PY
  local d="$scratch/publish/generator-$commit.d"
  if bash "$scratch/entry.sh" > "$scratch/entry.out" 2>&1; then
    cat "$scratch/entry.out"; echo "published through the build entry"
  else
    cat "$scratch/entry.out"
    # On main the entry refuses while deploy/build-toolchain.txt names SDK 10.0.115, which is no longer installed
    # (beb655a likewise); moving the pin is the separate toolchain job. Only that refusal is accepted here: the same
    # restore and publish as tools/tablegen/publish.sh's build phase then run from this clean worktree with the
    # installed SDK, and are packaged as publish.sh packages them.
    grep -q "the recorded SDK 10.0.115 at /usr/lib/dotnet is not installed" "$scratch/entry.out" || return 1
    echo "== the build entry refused for the SDK pin only; publishing with publish.sh's restore and publish"
    local art="$scratch/art" out="$scratch/built"; rm -rf "$art" "$out"
    local props=(-p:Configuration=Release -r linux-x64 -p:SelfContained=true --artifacts-path "$art"
                 -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false -p:ImportDirectoryPackagesProps=false)
    dotnet restore src/MudMaps.TableGen/MudMaps.TableGen.csproj --disable-build-servers --locked-mode --configfile "$repo/nuget.config" "${props[@]}" -nologo -v q || return 1
    dotnet publish src/MudMaps.TableGen/MudMaps.TableGen.csproj --disable-build-servers --no-restore "${props[@]}" --self-contained -o "$out" -m:1 -nologo -v q || return 1
    restore_locks || return 1
    mkdir -p "$d" && cp -R "$out" "$d/gen" || return 1
    local identity; identity=$(python3 -I tools/tablegen/table_version.py print) || return 1
    [[ "$("$d/gen/MudMaps.TableGen" --check-identity)" == "identity $identity"$'\n'"folder t${identity/\//-}" ]] || { echo "identity mismatch"; return 1; }
    [[ -z "$(find "$d/gen" ! -type f ! -type d -print -quit)" ]] || { echo "a link or special file"; return 1; }
    (cd "$d/gen" && find . -type f ! -name SHA256SUMS -printf '%P\n' | LC_ALL=C sort | xargs -d '\n' sha256sum > SHA256SUMS)
    sha256sum "$d/gen/SHA256SUMS" | cut -d' ' -f1 > "$d/gen.sha256"
    echo "sdk $(dotnet --version)" > "$d/BUILD_ENV"
    chmod -R a-w "$d"
  fi
  [[ -d "$d/gen" ]] || { echo "no published folder $d"; return 1; }
  echo "published $d"; echo "gen.sha256 $(cat "$d/gen.sha256")"
  ( cd "$d/gen" && sha256sum SHA256SUMS && [[ "$(sha256sum SHA256SUMS | cut -d' ' -f1)" == "$(cut -d' ' -f1 ../gen.sha256)" ]] )
}

identity() {
  local g
  for g in "$BASELINE" "$scratch/publish/generator-$commit.d"; do
    echo "== $g"; env -i PATH=/usr/bin:/bin HOME=/tmp "$g/gen/MudMaps.TableGen" --check-identity | tee "$scratch/identity.out" || return 1
    grep -qx "identity 1/v2" "$scratch/identity.out" && grep -qx "folder t1-v2" "$scratch/identity.out" || return 1
  done
}

sandbox() {
  local out="$scratch/sandbox.out"
  MUDMAPS_REQUIRE_SANDBOX=1 MUDMAPS_SANDBOX_GENERATOR="$scratch/publish/generator-$commit.d" MUDMAPS_BASELINE_GENERATOR="$BASELINE" \
    python3 -I tools/tablegen/test_sandbox.py > "$out" 2>&1; local rc=$?
  cat "$out"
  grep -q "skipped" "$out" && { echo "a sandbox test skipped (B5: a skip is a failure)"; return 1; }
  [[ $rc == 0 ]] && grep -qx "OK" "$out"
}

parity() {
  # tools/tables_b_parity.py: the beb655a generator twice (the control) and this commit's once, every manifest
  # repository's release, then index; every exit checked, every release file required, bytes compared after normalising
  # only the named run-time values (see its docstring).
  local p="$scratch/parity"; chmod -R u+w "$p" 2>/dev/null; rm -rf "$p"; mkdir -p "$p"
  python3 -I tools/tables_b_parity.py "$BASELINE/gen" "$scratch/publish/generator-$commit.d/gen" "$p"
}

evidence() {
  echo "== anchors (the Q6 command's literal values; RESULT-B.md and the route result quote these)"
  sha256sum tools/tablegen/q6-copy.py tools/tablegen/tablegen-preflight.sh tools/tablegen/driver.py tools/tablegen/driver-loader.py \
    tools/tablegen/mudmaps-tablegen-next.service tools/tablegen/mudmaps-tablegen.service
  echo "gen.sha256 $(cut -d' ' -f1 "$scratch/publish/generator-$commit.d/gen.sha256")"
  echo "== covered diff (src/) against beb655a"
  git diff --stat beb655a4d1807c2c3ed2a9cb0154aa66d94ac655 HEAD -- src/
  git diff beb655a4d1807c2c3ed2a9cb0154aa66d94ac655 HEAD -- src/
  echo "== every ownerRule call site"
  grep -rn "ownerRule:" src/ --include='*.cs'
  echo "== real is-enabled reads (r3.6 J1; reads only)"
  systemctl --user is-enabled atlasvault-routes-sweep.service; echo "exit $?"
  systemctl --user is-enabled nonexist-xyz.timer; echo "exit $?"
  echo "== no mm-q6-* or mm-t* unit is left"
  local left; left=$(systemctl --user list-units --all --plain --no-legend --no-pager 'mm-q6-*' 'mm-t*')
  echo "${left:-(none)}"; [[ -z $left ]]
  echo "== no fixture is left"; ls -d /mnt/mudmaps/tmp/mm-sbx-* 2>/dev/null && return 1; echo "(none)"
}

step window window
step tree tree
step pin pin
step build build
step dotnet-suite dotnet_suite
step internal-repos internal_repos
step python-suites python_suites
step publish publish
step identity identity
step sandbox sandbox
step parity parity
step evidence evidence
chmod -R u+w "$scratch" 2>/dev/null; rm -rf "$scratch/parity" "$scratch/art" "$scratch/built" 2>/dev/null
echo "TABLES-B VERIFY PASS $commit" | tee "$logs/RESULT.txt"
exit 0
