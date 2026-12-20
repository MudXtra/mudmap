# page-parity

Proof that a change leaves the map pages as they were: the same `/api/research` requests and replies, the same
computed colours and interaction styles, the same markup outside the map SVG, the same map SVG subtree at the load and
room-community steps, and the same pixels under security review's rule R4c-P, on Space and City at 1440×900 and
390×844. The Connect page is the one place allowed to differ.

1. `snapshot.sh <repos dir> <tmp dir> <owner/repo>...` copies the graphs once to a directory outside any git checkout.
2. `run.sh <image> <port> <tmp dir> <out>/<run>` seven times, one after the other, on one host in one window: A1 to A4
   from the old image, then B1 to B3 from the new one. Each container is loopback-only, read-only, has no token, and
   is removed afterwards.
3. `python3 -P compare.py <out>/A1 <out>/A2 <out>/A3 <out>/A4 <out>/B1 <out>/B2 <out>/B3 <out>/report` exits 0 when
   everything matches (needs Pillow and NumPy).
4. Afterwards: `chmod -R u+w <tmp dir> && rm -rf <tmp dir>` (the snapshot is read-only by design), and check that no
   `mm-parity-*` container is left (`docker ps -a`).

What the browser loads: only `http://127.0.0.1:<port>`. The PR fixture answers `GET /api/research/prs` and
`GET /api/research/pr`. Every other `/api/research*` request is fetched with `route.fetch()` and fulfilled with the
server's own unmodified reply (same status, headers and bytes), logged as `fetched`, so its reply can be recorded before
the page moves on; a reply that cannot be fetched fails the step. Every other loopback request passes through with
`route.continue()` and no overrides. Everything else is aborted and logged.

Rendering is fixed at the source for every run (R4c-P step 0): the Chromium flags in `LAUNCH_ARGS`,
`deviceScaleFactor: 1`, and `document.fonts.ready` plus two animation frames before each screenshot. The map SVG is
hidden for each screenshot (Q3 method (b)), so the whole frame is compared; where the map was, the stage background
shows in every run.

Do not loosen the comparison, or change a threshold, the dilation, the run counts or the flags, to make a run pass: a
difference is a finding.
