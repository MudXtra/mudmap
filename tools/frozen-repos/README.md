# Frozen clone root for the test suite

`pins.txt` holds one line per repository the component tables cover: `owner/repo commit branch`. It is the clone root the
goldens and the every-component check were taken from (MudBlazor dev at `e8bd7898c`).

Build a root from the local clones (no network; the source clones are only read) and run the suite against it:

```bash
tools/frozen-repos/build-frozen-root.sh /mnt/mudmaps/tmp/frozen-repos
MUDMAPS_REPOS_ROOT=/mnt/mudmaps/tmp/frozen-repos dotnet test MudMaps.slnx -c Release --disable-build-servers
```

Never point `MUDMAPS_REPOS_ROOT` at the live clones (`/mnt/mudmaps/InternalRepos`): they move, and the two `OracleTests`
goldens pinned to `e8bd7898c` then fail. A new golden moves its pin here in the same commit.
