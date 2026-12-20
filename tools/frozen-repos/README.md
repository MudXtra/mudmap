# Frozen clone root for the test suite

`pins.txt` holds one line per repository the component tables cover: `owner/repo commit branch`. It is the clone root the
goldens and the every-component check were taken from (MudBlazor dev at `e8bd7898c`).

`build-frozen-root.sh OUT SOURCE` clones each pin from `SOURCE/<owner>/<repo>` (no network) and checks out the pinned
commit on its branch. Every source must hold the whole content of its pinned commit. The partial clones that
`tools/refresh_repos.py` makes (`--filter=blob:none`) do not, and the builder refuses them. After each checkout it checks
that every object is present and the worktree is clean; any gap stops it with exit 1 and names the repository.

From nothing, fetch the full content of each pin from GitHub into a disposable source folder, then build the root
(about a minute; [docs/REBUILD.md](../../docs/REBUILD.md), step 2, has the same commands):

```bash
SOURCE=/mnt/mudmaps/tmp/pinned-sources      # disposable; must not exist yet
FROZEN=/mnt/mudmaps/frozen-repos            # new or empty
while read -r repo commit branch; do
  [ -z "$repo" ] && continue
  git init --quiet --initial-branch="$branch" "$SOURCE/$repo"
  git -C "$SOURCE/$repo" -c fetch.fsckObjects=true fetch --quiet --depth=1 --no-tags \
    "https://github.com/$repo.git" "$commit"
  git -C "$SOURCE/$repo" update-ref "refs/heads/$branch" "$commit"
done < tools/frozen-repos/pins.txt
tools/frozen-repos/build-frozen-root.sh "$FROZEN" "$SOURCE"
MUDMAPS_REPOS_ROOT="$FROZEN" dotnet test MudMaps.slnx -c Release --disable-build-servers
```

Full (unfiltered) local clones work as `SOURCE` too. `test_build_frozen_root.py` here covers the builder: a full and a
shallow full-content source pass; a partial clone and a source with a missing object fail.

Never point `MUDMAPS_REPOS_ROOT` at the live clones (`/mnt/mudmaps/InternalRepos`): they move, and the two `OracleTests`
goldens pinned to `e8bd7898c` then fail. A new golden moves its pin here in the same commit.
