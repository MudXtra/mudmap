# Published skills (the `skills/` folder)

Each folder `skills/{name}/{version}/` is one published version, served at `/skills/{name}/{version}.zip` and listed in
`published.json` (the last listed version of a name is its latest). A published version's bytes never change.
This file lives in `tools/skills/` because every file under `skills/` except `published.json` is embedded and served.

To publish a new version of a skill text:
1. Add the folder `skills/{name}/{new version}/` with `SKILL.md`, `agents/openai.yaml` and any `references/*.md`.
   Remove the old version's folder if the site should stop serving it.
2. In `published.json`, replace or add the entry. Take `size` and `sha256` from the zip as built
   (`SkillPackages.Build`), and `references` from the files, in ordinal order.
3. In `tests/MudMaps.Shared.Tests/SkillSourceHashTests.cs`, add a row per file with its sha256. Remove the old version's
   rows only if you removed its folder in step 1: the test asserts the exact set of embedded files.
4. Regenerate the agent-text goldens: `MUDMAPS_UPDATE_GOLDEN=1` on one run of the Shared tests, then review the diff.
5. If the scanner reports findings in text that is approved verbatim, list them exactly in
   `TextScanner.SkillSourceAllowances` under the new version's path, and report that in the review. Otherwise, fix the text.
6. If the Connect page's tested figures (`SkillTests`) belong to this skill, say what they now apply to, and update the
   note asserted in `tests/MudMaps.Shared.Tests/ConnectPageTests.cs` (`Components_shows_the_release_test...`) to match.

Apart from that note, nothing else names a skill version: the server, the agent text, the Connect page and the tests read
`published.json`.
