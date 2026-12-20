// page-parity capture: drive the map pages of one running Mud Maps container through a fixed script and record what
// the pages sent and got from /api/research, the computed style of the colour and interaction elements, and a
// screenshot after each step. Run it once against the old image and once against the new one, on the same frozen
// data, then compare the two output folders with compare.py.
//
//   NODE_PATH=<dir holding the playwright package> node capture.mjs <base url> <out dir>
//
// The base URL must be a loopback address (http://127.0.0.1:<port>); anything else is refused. The browser is
// told to block every request that leaves that origin, so only 127.0.0.1 is ever loaded.
//
// PR data (security review N10, R4b-3): PARITY_FIXTURE=<dir> names a fixture captured once from the public endpoints with
// a plain GET (no token, no cookies), kept outside git. Exactly two loopback paths are answered from it,
// GET /api/research/prs and GET /api/research/pr with their query strings, plus avatars.githubusercontent.com with one
// fixed PNG. /api/research* requests are fetched with route.fetch() (no overrides) and fulfilled with the server's own
// unmodified reply, so the reply can be recorded before the page moves on; they are logged as "fetched", and a reply
// that cannot be fetched fails the step (security review Q4, N10 as amended). Every other 127.0.0.1 request passes
// through unmodified (route.continue, no overrides); everything else is aborted. Every request, fulfilled, fetched,
// aborted or passed, is logged per step with its disposition, so a new outbound request fails the comparison even
// though it was blocked.
//
// Rendering (security review R4c-P step 0): every run launches Chromium with LAUNCH_ARGS, uses deviceScaleFactor 1, and
// before each screenshot waits for document.fonts.ready and two animation frames. The values are written to the report.
// The map canvas (security review Q3, method (b)): after the markup and styles are recorded, the map's SVG is given
// visibility:hidden for the screenshot and shown again afterwards, and the whole frame is compared. Where the canvas
// was, the stage background shows, and a see-through overlay above it shows that background instead of the map, the
// same in every run. The SVG's own attributes are recorded at the load and room-community steps (SVG_STEPS).
// Drawer motion (security review C1-C4): every page gets DRAWER_OVERRIDE as <style id="parity-no-drawer-transition">
// before any page script runs, so a drawer is painted once at its final position. After each screenshot the run checks
// that the override applied to every .mud-drawer (a run without it exits non-zero), and records the drawers' declared
// transition with the sheet disabled in styles["declared:.mud-drawer transition"], which is compared like any style.
// Page state (security review S1): each map step records the scroll, the focused element and the board's scroll offsets
// in state; s1t1.py checks that all 7 runs agree.
// PR board clicks (security review H1, H2, K4): pr-board waits for the toolbar slide before clicking, both PR clicks park the pointer at (0, 0), and state also records the hovered element and every scrolled element.
import { createRequire } from "node:module";
import { mkdirSync, writeFileSync, readFileSync, existsSync } from "node:fs";
import { join } from "node:path";

const require = createRequire(import.meta.url);
const { chromium } = require("playwright");

const [base, out] = process.argv.slice(2);
if (!base || !out) throw new Error("usage: capture.mjs <http://127.0.0.1:port> <out dir>");
const origin = new URL(base);
if (origin.protocol !== "http:" || origin.hostname !== "127.0.0.1") throw new Error("page-parity only loads http://127.0.0.1");
mkdirSync(out, { recursive: true });

// The fixture: index.json maps "/api/research/prs?<query>" and "/api/research/pr?<query>" to a file of reply bytes.
const fixtureDir = process.env.PARITY_FIXTURE;
const fixture = fixtureDir ? JSON.parse(readFileSync(join(fixtureDir, "index.json"), "utf8")) : {};
const fixtureBody = key => readFileSync(join(fixtureDir, fixture[key]));
const avatarPng = fixtureDir && existsSync(join(fixtureDir, "avatar.png")) ? readFileSync(join(fixtureDir, "avatar.png")) : Buffer.alloc(0);
const FIXTURE_PATHS = new Set(["/api/research/prs", "/api/research/pr"]);
const AVATAR_HOST = "avatars.githubusercontent.com";
// No Connect step may ask any of these for anything (security review Q8).
const VIDEO_HOSTS = /(^|\.)(youtube\.com|youtu\.be|ytimg\.com|googlevideo\.com|google\.com)$/;
const FONT_HOSTS = /(^|\.)(fonts\.googleapis\.com|fonts\.gstatic\.com|api\.fontshare\.com|cdn\.fontshare\.com)$/;

// PARITY_ONLY=space:1440 limits a trial run to one app and viewport; the full set is the default.
const only = process.env.PARITY_ONLY?.split(":");
const APPS = ["space", "city"].filter(a => !only || a === only[0]);
const VIEWPORTS = [{ name: "1440", width: 1440, height: 900 }, { name: "390", width: 390, height: 844 }].filter(v => !only || v.name === only[1]);

// Colour and interaction elements whose computed style must not change (design 2.4 b).
const STYLE_SELECTORS = [
  ".mm-nav .mm-nav-on", ".mm-nav .mud-button", ".mm-search", ".mm-search .mud-input", ".mm-scope-chip",
  ".mm-research .mud-tab", ".mm-research .mud-tab-active", ".mm-research .mud-toggle-item", ".mm-research .mud-chip",
  ".mm-research .mud-switch", ".mm-research .mud-button-filled", ".mm-research .mm-output", ".mm-board", ".mm-board .mud-chip",
  ".mm-pr-row", ".mm-pr-label", ".mm-stage", ".mm-footer", ".mm-footer-age", ".mm-community", ".mm-sheet-heading",
];
const STYLE_PROPS = ["color", "background-color", "border-top-color", "border-bottom-color", "outline-color", "opacity",
  "font-family", "font-size", "font-weight", "box-shadow", "fill", "stroke", "text-decoration-line", "visibility", "display"];
// The map canvas animates: it is hidden for every screenshot (method (b)) and compared by requests, styles and, at
// SVG_STEPS, its own attributes.
const CANVAS = ".mm-stage svg";
const SVG_STEPS = new Set(["load", "room-community"]);
// R4c-P step 0, identical for every run. Not to be tuned per step or per image.
const LAUNCH_ARGS = ["--font-render-hinting=none", "--disable-lcd-text", "--disable-gpu", "--disable-partial-raster", "--force-color-profile=srgb"];
const DEVICE_SCALE_FACTOR = 1;
const SETTLE = "document.fonts.ready, then two requestAnimationFrame ticks, before every screenshot";
const DRAWER_OVERRIDE = ".mud-drawer{transition:none !important}";

const report = { base, startedAt: new Date().toISOString(), fixture: fixtureDir ?? null,
  render: { launchArgs: LAUNCH_ARGS, deviceScaleFactor: DEVICE_SCALE_FACTOR, settle: SETTLE, canvas: "method (b): visibility:hidden on " + CANVAS + " for the screenshot",
    drawerTransitionOverride: DRAWER_OVERRIDE },
  steps: [], blocked: [], unfixtured: [], unavailable: [] };

// Fonts loaded and two frames painted, then the screenshot (R4c-P step 0).
async function settleFrames(page) {
  await page.evaluate(async () => {
    await document.fonts.ready;
    await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
  });
}

// The map SVG's subtree: every element's tag, its attributes (sorted) and its computed fill, stroke and opacity.
// Generated ids are normalised as in dom().
async function svgTree(page) {
  return page.evaluate(canvas => [...document.querySelectorAll(canvas)].map(svg => [svg, ...svg.querySelectorAll("*")].map(el => {
    const cs = getComputedStyle(el);
    const attrs = [...el.attributes].filter(a => !a.name.startsWith("_bl_")).map(a => [a.name, a.value]).sort((x, y) => x[0] < y[0] ? -1 : x[0] > y[0] ? 1 : 0);
    return { tag: el.tagName.toLowerCase(), attrs, fill: cs.fill, stroke: cs.stroke, opacity: cs.opacity, color: cs.color };
  })), CANVAS);
}

async function waitQuiet(page, ms = 600) {
  try { await page.waitForLoadState("networkidle", { timeout: 20000 }); } catch { /* recorded by the request log */ }
  await page.waitForTimeout(ms);
  // Let finite transitions (a tab underline moving; drawers do not slide, see DRAWER_OVERRIDE) end before anything is
  // measured. The map's endless animations are left running: the canvas is masked and compared by requests and styles only.
  await page.evaluate(() => Promise.race([
    Promise.all(document.getAnimations().filter(a => a.effect?.getTiming().iterations !== Infinity).map(a => a.finished.catch(() => null))),
    new Promise(r => setTimeout(r, 5000)),
  ])).catch(() => null);
  await page.waitForTimeout(200);
}

async function styles(page) {
  return page.evaluate(({ selectors, props }) => {
    const result = {};
    for (const sel of selectors) {
      result[sel] = [...document.querySelectorAll(sel)].slice(0, 40).map(el => {
        const cs = getComputedStyle(el);
        return Object.fromEntries(props.map(p => [p, cs.getPropertyValue(p)]));
      });
    }
    return result;
  }, { selectors: STYLE_SELECTORS, props: STYLE_PROPS });
}

// The rendered page outside the map canvas, as markup: what the screenshot shows, without the rasteriser. Values that
// differ on every load whatever the build (generated element ids, the canvas itself) are normalised first.
async function dom(page) {
  return page.evaluate(canvas => {
    const root = document.body.cloneNode(true);
    root.querySelectorAll(canvas).forEach(el => el.replaceWith(document.createComment("canvas")));
    root.querySelectorAll("script").forEach(el => el.remove());
    // MudBlazor gives inputs, menus and popovers a random id on every load; references to them follow it.
    const generated = ["id", "for", "aria-controls", "aria-labelledby", "aria-describedby", "aria-owns", "aria-activedescendant", "data-popover-id"];
    for (const el of root.querySelectorAll("*")) {
      for (const name of generated) if (el.hasAttribute(name)) el.setAttribute(name, "<id>");
      for (const attr of [...el.attributes]) if (attr.name.startsWith("_bl_")) el.removeAttribute(attr.name);
      if (el.hasAttribute("data-ticks")) el.setAttribute("data-ticks", "<clock>"); // MudPopover's open time
    }
    // The data is frozen but the clock is not: the footer's data age depends on when the container started.
    root.querySelectorAll(".mm-footer-age").forEach(el => { if (/Updated .* ago/.test(el.textContent)) el.textContent = "Updated <age>"; });
    return root.outerHTML.replace(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/gi, "<guid>");
  }, CANVAS);
}

async function step(ctx, page, name, action, opts = {}) {
  // Up to 3 calls per step (a page load makes 1-2), so a step never starts with less than that left in the window.
  await pace();
  const entry = { app: ctx.app, viewport: ctx.vp.name, name, kind: opts.kind ?? "map", ok: true, error: null, requests: [], log: [] };
  ctx.current = entry;
  try {
    await action();
    await waitQuiet(page);
  } catch (e) {
    entry.ok = false;
    entry.error = String(e.message || e).split("\n")[0];
  }
  // Every reply body is read before the step ends: a body still being read when the page moves on would be lost.
  await Promise.allSettled(ctx.pending.splice(0));
  // A research reply that could not be fetched fails the step, so two broken pages can never match (Q4 condition 2).
  const lost = entry.requests.filter(r => r.unavailable);
  if (lost.length) { entry.ok = false; entry.error = `research reply unavailable: ${lost.map(r => r.path).join(", ")}`; }
  entry.footer = await page.locator(".mm-footer").first().innerText({ timeout: 2000 }).catch(() => null);
  entry.styles = await styles(page);
  entry.dom = await dom(page);
  if (entry.kind === "map" && SVG_STEPS.has(name)) entry.svg = await svgTree(page);
  // The scope chip's box at full precision (the R4a-chip-corner exception is bounded by it).
  entry.chips = await page.evaluate(() => [...document.querySelectorAll(".mm-scope-chip")].map(el => {
    const r = el.getBoundingClientRect();
    return { text: el.textContent.trim(), x: r.x, y: r.y, width: r.width, height: r.height };
  }));
  const file = `${ctx.app}-${ctx.vp.name}-${String(report.steps.length).padStart(2, "0")}-${name}.png`;
  entry.canvasHidden = await page.evaluate(canvas => {
    const els = [...document.querySelectorAll(canvas)];
    els.forEach(el => el.style.setProperty("visibility", "hidden", "important"));
    return els.length;
  }, CANVAS);
  await settleFrames(page);
  await page.screenshot({ path: join(out, file), animations: "disabled", caret: "hide", fullPage: !!opts.fullPage });
  await page.evaluate(canvas => document.querySelectorAll(canvas).forEach(el => el.style.removeProperty("visibility")), CANVAS);
  // C4: the override applied to every drawer, then the drawers' declared transition with the sheet disabled; S1: page state.
  const drawers = await page.evaluate(() => {
    const sheet = document.getElementById("parity-no-drawer-transition");
    const els = [...document.querySelectorAll(".mud-drawer")];
    const unapplied = els.filter(el => getComputedStyle(el).transitionProperty !== "none").length;
    const a = document.activeElement;
    const board = [...document.querySelectorAll(".mm-board")].flatMap(b => [b, ...b.querySelectorAll("*")])
      .filter(el => el.matches(".mm-board") || /auto|scroll|hidden/.test(getComputedStyle(el).overflowY)).map(el => [String(el.className?.baseVal ?? el.className), el.scrollTop]);
    const h = [...document.querySelectorAll(":hover")].at(-1);
    const hover = h ? [h.tagName, String(h.className?.baseVal ?? h.className)] : null;
    const scrolled = [...document.querySelectorAll("*")].filter(el => el.scrollTop !== 0 || el.scrollLeft !== 0)
      .map(el => [el.tagName, String(el.className?.baseVal ?? el.className), el.scrollLeft, el.scrollTop]);
    const state = { scroll: [scrollX, scrollY], active: a && [a.tagName, String(a.className?.baseVal ?? a.className), a.getAttribute("aria-label")], board, hover, scrolled };
    if (!sheet || unapplied) return { sheet: !!sheet, unapplied, state };
    sheet.disabled = true;
    const declared = els.map(el => { const cs = getComputedStyle(el); return [cs.transitionProperty, cs.transitionDuration, cs.transitionTimingFunction, cs.transitionDelay]; });
    sheet.disabled = false;
    return { sheet: true, unapplied, declared, state };
  });
  if (!drawers.sheet || drawers.unapplied) throw new Error(`${ctx.app}-${ctx.vp.name} ${name}: drawer override not applied (sheet ${drawers.sheet}, ${drawers.unapplied} drawer(s) without it)`);
  entry.styles["declared:.mud-drawer transition"] = drawers.declared;
  if (entry.kind === "map") entry.state = drawers.state;
  entry.screenshot = file;
  entry.url = new URL(page.url()).pathname + new URL(page.url()).search;
  entry.title = await page.title().catch(() => null);
  if (entry.kind === "connect") {
    const video = entry.log.filter(r => VIDEO_HOSTS.test(r.host));
    if (video.length && entry.ok) { entry.ok = false; entry.error = `request to a video host: ${video.map(r => r.url).join(", ")}`; }
  }
  report.steps.push(entry);
  ctx.current = null;
}

// Every browser context reaches the container from one address, so the whole capture is one research client: it
// must stay under the per-client window (30 calls a minute) on its own. It waits rather than raise any limit.
const researchCalls = [];
const WINDOW_BUDGET = 22;
async function pace() {
  for (;;) {
    const now = Date.now();
    while (researchCalls.length && now - researchCalls[0] > 61000) researchCalls.shift();
    if (researchCalls.length < WINDOW_BUDGET) return;
    await new Promise(r => setTimeout(r, 1000));
  }
}

// Starts waiting for the reply to this tool's /api/research call before acting, so a fast reply is never missed.
async function andReply(page, tool, action) {
  const reply = page.waitForResponse(r => new URL(r.url()).pathname === "/api/research" && r.request().method() === "POST"
    && (r.request().postData() ?? "").includes(`"tool":"${tool}"`), { timeout: 30000 });
  await action();
  await reply;
}

async function mapData(page) {
  const r = await page.request.get(new URL("/api/map", base).href);
  return r.ok() ? r.json() : null;
}

// The Connect tabs (design 02321 sections 1.2, 1.3; security review R4b-5). The strip shipped as a group of links
// (MapNav's pattern): the tab you are on is a button marked aria-current="page", each other tab a link to its address.
// An image without the strip (R3 and before) has no direct-open address, so these steps run only where it exists;
// compare.py checks them B against B2.
const STRIP = "nav.mm-connect-tabs";
async function tabState(page) {
  return page.evaluate(strip => {
    const a = document.activeElement;
    const nav = document.querySelector(strip);
    const items = nav ? [...nav.querySelectorAll(".mud-button-root")] : [];
    const panel = document.querySelector("section.mm-connect-panel");
    const heading = panel && document.getElementById(panel.getAttribute("aria-labelledby") ?? "");
    const cs = a ? getComputedStyle(a) : null;
    return {
      path: location.pathname, title: document.title, navLabel: nav?.getAttribute("aria-label") ?? null,
      items: items.map(i => ({ label: i.textContent.trim(), tag: i.tagName, href: i.getAttribute("href"), current: i.getAttribute("aria-current") })),
      selected: items.filter(i => i.getAttribute("aria-current") === "page").map(i => i.textContent.trim()),
      panelHeading: heading?.tagName === "H2" && panel.contains(heading) ? heading.textContent.trim() : null,
      h2Count: panel ? panel.querySelectorAll("h2").length : 0,
      active: a ? { tag: a.tagName, text: (a.textContent ?? "").trim().slice(0, 40), href: a.getAttribute("href"),
        current: a.getAttribute("aria-current"), inStrip: !!nav?.contains(a), inPanel: !!panel?.contains(a),
        ring: cs ? { outline: cs.outlineStyle === "none" || cs.outlineWidth === "0px" ? "none" : `${cs.outlineStyle} ${cs.outlineWidth} ${cs.outlineColor}`, shadow: cs.boxShadow,
          background: cs.backgroundColor, border: cs.borderTopColor } : null } : null,
    };
  }, STRIP);
}

function expectTab(st, label, path) {
  const problems = [];
  if (st.selected.length !== 1 || st.selected[0] !== label) problems.push(`current ${JSON.stringify(st.selected)}, expected ${label}`);
  for (const i of st.items) {
    if (i.label === label && (i.tag !== "BUTTON" || i.href !== null)) problems.push(`current item ${JSON.stringify(i)}`);
    if (i.label !== label && (i.tag !== "A" || !i.href || i.current !== null)) problems.push(`other item ${JSON.stringify(i)}`);
  }
  if (st.path !== path) problems.push(`path ${st.path}, expected ${path}`);
  if (st.panelHeading !== label || st.h2Count !== 1) problems.push(`panel h2 ${st.panelHeading} (${st.h2Count}), expected ${label}`);
  if (st.navLabel !== "Connect sections") problems.push(`nav label ${st.navLabel}`);
  if (!st.title?.startsWith(`${label} · Connect · `)) problems.push(`title ${st.title}`);
  if (problems.length) throw new Error(problems.join("; "));
}

async function openTabs(page, url) {
  await page.goto(url, { waitUntil: "load" });
  await page.locator(STRIP).waitFor({ timeout: 60000 });
  await page.locator("section.mm-connect-panel h2").first().waitFor({ timeout: 30000 });
}

const heading = (page, label) => page.locator("section.mm-connect-panel h2", { hasText: label });
// A focus indicator is visible when the focused element's outline, shadow, background or border differs from the same
// element unfocused (MudBlazor buttons mark focus with a background, not an outline).
const focusVisible = (ring, rest) => !!ring && !!rest && (ring.outline !== rest.outline || ring.shadow !== rest.shadow
  || ring.background !== rest.background || ring.border !== rest.border);
async function restStyles(page) {
  return page.evaluate(strip => [...document.querySelectorAll(`${strip} .mud-button-root`)].map(el => {
    const cs = getComputedStyle(el);
    return { label: el.textContent.trim(), outline: cs.outlineStyle === "none" || cs.outlineWidth === "0px" ? "none" : `${cs.outlineStyle} ${cs.outlineWidth} ${cs.outlineColor}`, shadow: cs.boxShadow,
      background: cs.backgroundColor, border: cs.borderTopColor };
  }), STRIP);
}

async function connectTabs(ctx, page, app) {
  const root = new URL(`/${app}/`, base).href;
  // The presence check is a page load of its own: its requests go to a scratch record, not to the step before it.
  ctx.current = { requests: [], log: [] };
  const has = await page.goto(new URL("connect", root).href, { waitUntil: "load" }).then(r => r?.status() === 200).catch(() => false)
    && await page.locator(STRIP).waitFor({ timeout: 60000 }).then(() => true).catch(() => false);
  await Promise.allSettled(ctx.pending.splice(0));
  ctx.current = null;
  if (!has) { report.tabsAbsent = true; return; }
  const k = { kind: "connect", fullPage: true };
  const mcp = `/${app}/connect`, comp = `/${app}/connect/components`;
  await step(ctx, page, "tab-mcp-direct", async () => {
    await openTabs(page, new URL("connect", root).href);
    await waitQuiet(page);
    const st = await tabState(page);
    expectTab(st, "MCP", mcp);
    // After a direct open, focus is at the top of the page, not in the strip or the panel.
    if (st.active?.inStrip || st.active?.inPanel) throw new Error(`focus starts at ${JSON.stringify(st.active)}`);
    ctx.aria = await page.locator("main, body").first().ariaSnapshot();
    ctx.first = st;
  }, k);
  Object.assign(report.steps.at(-1), { aria: ctx.aria ?? null, state: ctx.first ?? null });
  await step(ctx, page, "tab-keyboard", async () => {
    // From the top: Tab reaches the strip in order (the current tab, then each other tab), each with a visible focus
    // ring; Enter on a tab link opens it; Tab from the strip moves into the panel. Each press is recorded.
    const trace = ctx.keys = [];
    await openTabs(page, new URL("connect", root).href);
    await page.locator("h1").first().focus();
    const rest = await restStyles(page);
    trace.push({ unfocused: rest });
    const seen = [];
    let st;
    for (let i = 0; i < 12; i++) {
      await page.keyboard.press("Tab");
      st = await tabState(page);
      trace.push({ key: "Tab", active: st.active });
      if (st.active?.inStrip) {
        if (!focusVisible(st.active.ring, rest.find(r => r.label === st.active.text))) throw new Error(`no visible focus indicator on ${JSON.stringify(st.active)}`);
        seen.push(st.active.text);
        await settleFrames(page);
        await page.locator(STRIP).screenshot({ path: join(out, `${app}-${ctx.vp.name}-strip-focus-${st.active.text}.png`), animations: "disabled", caret: "hide" });
      } else if (seen.length) break;
    }
    const labels = st.items.map(x => x.label);
    if (JSON.stringify(seen) !== JSON.stringify(labels)) throw new Error(`Tab order in the strip ${JSON.stringify(seen)}, expected ${JSON.stringify(labels)}`);
    if (!st.active?.inPanel) throw new Error(`Tab from the strip went to ${JSON.stringify(st.active)}, not the panel`);
    // Back to the Components link with Shift+Tab, then Enter.
    for (let i = 0; i < seen.length - labels.indexOf("Components"); i++) await page.keyboard.press("Shift+Tab");
    const onLink = await tabState(page);
    trace.push({ key: "Shift+Tab", active: onLink.active });
    if (onLink.active?.text !== "Components" || onLink.active.tag !== "A") throw new Error(`Shift+Tab reached ${JSON.stringify(onLink.active)}`);
    await page.keyboard.press("Enter");
    await heading(page, "Components").waitFor({ timeout: 10000 });
    const after = await tabState(page);
    trace.push({ key: "Enter", path: after.path, selected: after.selected, heading: after.panelHeading, active: after.active });
    expectTab(after, "Components", comp);
  }, k);
  report.steps.at(-1).keys = ctx.keys ?? [];
  await step(ctx, page, "tab-components-click", async () => {
    await openTabs(page, new URL("connect", root).href);
    await page.locator(STRIP).getByRole("link", { name: "Components", exact: true }).click();
    await heading(page, "Components").waitFor({ timeout: 10000 });
    await page.locator(".mm-skill-download, .mm-skill-paused").first().waitFor({ timeout: 10000 });
    expectTab(await tabState(page), "Components", comp);
  }, k);
  await step(ctx, page, "tab-components-reload", async () => {
    await page.reload({ waitUntil: "load" });
    await heading(page, "Components").waitFor({ timeout: 60000 });
    await page.locator(".mm-skill-download, .mm-skill-paused").first().waitFor({ timeout: 10000 });
    expectTab(await tabState(page), "Components", comp);
  }, k);
  await step(ctx, page, "tab-mcp-back", async () => {
    await page.goBack({ waitUntil: "load" });
    await heading(page, "MCP").waitFor({ timeout: 30000 });
    expectTab(await tabState(page), "MCP", mcp);
  }, k);
  await step(ctx, page, "tab-components-forward", async () => {
    await page.goForward({ waitUntil: "load" });
    await heading(page, "Components").waitFor({ timeout: 30000 });
    await page.locator(".mm-skill-download, .mm-skill-paused").first().waitFor({ timeout: 10000 });
    expectTab(await tabState(page), "Components", comp);
  }, k);
  await step(ctx, page, "tab-components-direct", async () => {
    await openTabs(page, new URL("connect/components", root).href);
    await page.locator(".mm-skill-download, .mm-skill-paused").first().waitFor({ timeout: 10000 });
    ctx.card = await page.locator(".mm-skill-card").innerText();
    const st = await tabState(page);
    expectTab(st, "Components", comp);
    if (st.active?.inStrip || st.active?.inPanel) throw new Error(`focus starts at ${JSON.stringify(st.active)}`);
  }, k);
  report.steps.at(-1).card = ctx.card ?? null;
  await step(ctx, page, "tab-mcp-click", async () => {
    await page.locator(STRIP).getByRole("link", { name: "MCP", exact: true }).click();
    await heading(page, "MCP").waitFor({ timeout: 10000 });
    expectTab(await tabState(page), "MCP", mcp);
  }, k);
  await step(ctx, page, "tab-mcp-alias", async () => {
    // connect/mcp opens the MCP tab and is replaced in place by the canonical address.
    await openTabs(page, new URL("connect/mcp", root).href);
    await page.waitForURL(u => new URL(u).pathname === mcp, { timeout: 10000 });
    expectTab(await tabState(page), "MCP", mcp);
  }, k);
}

const browser = await chromium.launch({ args: LAUNCH_ARGS });
try {
  for (const app of APPS) {
    for (const vp of VIEWPORTS) {
      const context = await browser.newContext({ viewport: { width: vp.width, height: vp.height }, deviceScaleFactor: DEVICE_SCALE_FACTOR, reducedMotion: "reduce",
        locale: "en-US", timezoneId: "UTC", colorScheme: "light" });
      // Loopback only: anything for another origin (fonts, avatars) is blocked, the same way in both runs.
      const ctx = { app, vp, current: null, pending: [] };
      await context.route("**/*", async route => {
        const req = route.request();
        const u = new URL(req.url());
        const target = ctx.current ?? report.steps.at(-1) ?? { requests: [], log: [] };
        const loopback = u.origin === origin.origin;
        const local = u.pathname + u.search;
        if (loopback && req.method() === "GET" && FIXTURE_PATHS.has(u.pathname)) {
          const known = Object.hasOwn(fixture, local);
          target.log.push({ method: req.method(), host: u.hostname, url: local, disposition: known ? "fulfilled" : "aborted-unfixtured" });
          if (!known) { report.unfixtured.push(local); return route.abort(); }
          const body = fixtureBody(local);
          let parsed; try { parsed = JSON.parse(body.toString("utf8")); } catch { parsed = body.toString("utf8"); }
          target.requests.push({ method: req.method(), path: local, request: null, status: 200, body: parsed, fixture: true });
          return route.fulfill({ status: 200, contentType: "application/json; charset=utf-8", body });
        }
        if (!loopback && u.hostname === AVATAR_HOST) {
          target.log.push({ method: req.method(), host: u.hostname, url: u.origin + u.pathname + u.search, disposition: "fulfilled" });
          return route.fulfill({ status: 200, contentType: "image/png", body: avatarPng });
        }
        if (!loopback) {
          report.blocked.push(u.origin);
          target.log.push({ method: req.method(), host: u.hostname, url: u.origin + u.pathname + u.search, disposition: "aborted" });
          return route.abort();
        }
        // Loopback: passed through unmodified. /api/* and /skills/* are logged by method and address; static files
        // carry build fingerprints and are logged as "asset" so the comparison can tell them apart.
        const api = u.pathname.startsWith("/api/") || u.pathname.startsWith("/skills/");
        const research = u.pathname.startsWith("/api/research");
        const logged = { method: req.method(), host: u.hostname, url: local, disposition: research ? "fetched" : api ? "passed" : "asset" };
        if (api && req.method() !== "GET" && u.pathname !== "/api/research") logged.request = req.postData();
        target.log.push(logged);
        if (u.pathname === "/api/research" && req.method() === "POST") researchCalls.push(Date.now());
        if (research) {
          // The research calls' replies are compared byte for byte, so they are fetched here and handed to the page
          // unmodified (same status, headers and body), as in R1: a reply read after the page has moved on is gone
          // from the browser's cache and cannot be recorded. Nothing about the request or the reply is changed.
          const rec = { method: req.method(), path: local, request: req.postData(), status: 0, body: null };
          target.requests.push(rec);
          const done = (async () => {
            const response = await route.fetch();
            const raw = await response.body();
            rec.status = response.status();
            const t = raw.toString("utf8");
            try { rec.body = JSON.parse(t); } catch { rec.body = t; }
            await route.fulfill({ response, body: raw });
          })();
          ctx.pending.push(done.catch(e => {
            rec.unavailable = true;
            rec.body = `<reply unavailable: ${String(e.message || e).split("\n")[0]}>`;
            report.unavailable.push(local);
          }));
          return done.catch(() => route.abort().catch(() => null));
        }
        return route.continue();
      });
      const page = await context.newPage();
      // security review C2: the drawer override, before any page script, on every page of every run.
      await page.addInitScript(css => { const add = () => { const st = document.createElement("style"); st.id = "parity-no-drawer-transition"; st.textContent = css; document.documentElement.appendChild(st); }; if (document.documentElement) add(); else document.addEventListener("DOMContentLoaded", add); }, DRAWER_OVERRIDE);
      const root = new URL(`/${app}/`, base).href;

      await step(ctx, page, "load", async () => {
        await page.goto(root, { waitUntil: "load" });
        await page.locator(CANVAS).first().waitFor({ timeout: 60000 });
      });
      await step(ctx, page, "search", async () => {
        const field = page.getByPlaceholder("Search rooms, classes, components…");
        await andReply(page, "query_graph", () => field.fill("MudDataGrid"));
      });
      await step(ctx, page, "room-community", async () => {
        const data = await mapData(page);
        const hood = data?.hoods?.find(h => data.clusters?.some(c => c.hood === h.key)) ?? data?.hoods?.[0];
        if (!hood) throw new Error("no area in the map data");
        await page.goto(`${root}?zoom=${encodeURIComponent(hood.key)}&room=0`, { waitUntil: "load" });
        await page.locator(CANVAS).first().waitFor({ timeout: 60000 });
        await waitQuiet(page);
        await andReply(page, "get_community", () => page.getByText(/^Full community/).first().click({ timeout: 20000 }));
      });
      await step(ctx, page, "drawer-open", async () => {
        await page.goto(root, { waitUntil: "load" });
        await page.locator(CANVAS).first().waitFor({ timeout: 60000 });
        await page.getByRole("button", { name: "Research", exact: true }).click();
        await page.getByLabel("Question or keywords").waitFor({ timeout: 10000 });
      });
      const drawer = page.locator(".mm-research");
      const run = tool => andReply(page, tool, () => drawer.getByRole("button", { name: "Run", exact: true }).click());
      await step(ctx, page, "query", async () => {
        await drawer.getByLabel("Question or keywords").fill("MudDataGrid");
        await drawer.locator(".mud-toggle-item", { hasText: "DFS" }).click();
        const slider = drawer.locator(".mud-slider input[type=range]").first();
        await slider.focus();
        await slider.press("ArrowRight"); // depth 3 -> 4
        await drawer.getByLabel("Token budget").first().fill("1500");
        await drawer.locator(".mud-chip", { hasText: "call" }).first().click();
        await drawer.locator(".mud-chip", { hasText: "field" }).first().click();
        await drawer.getByText("Rank code above docs").click(); // docs toggle off
        await run("query_graph");
      });
      await step(ctx, page, "node", async () => {
        await drawer.getByRole("tab", { name: "Node" }).click();
        await drawer.getByLabel("Node label or id").first().fill("MudDataGrid");
        await run("get_node");
      });
      await step(ctx, page, "neighbors", async () => {
        await drawer.getByRole("tab", { name: "Neighbors" }).click();
        const panel = drawer.locator(".mud-tabs-panels > div").nth(2);
        await panel.getByLabel("Node label or id").fill("MudDataGrid");
        await panel.getByLabel("Relation (any when empty)").fill("references");
        await page.keyboard.press("Escape");
        await run("get_neighbors");
      });
      await step(ctx, page, "path", async () => {
        await drawer.getByRole("tab", { name: "Path" }).click();
        await drawer.getByLabel("From", { exact: true }).fill("MudDataGrid");
        await drawer.getByLabel("To", { exact: true }).fill("MudTable");
        await drawer.getByText("Undirected (ignore edge direction)").click();
        await run("shortest_path");
      });
      await step(ctx, page, "hubs", async () => {
        await drawer.getByRole("tab", { name: "Hubs" }).click();
        await drawer.getByLabel("Hub percentile (hide nodes above it; empty = none)").fill("90");
        await run("god_nodes");
      });
      await step(ctx, page, "pr-impact", async () => {
        await drawer.getByRole("tab", { name: "PR impact" }).click();
        await page.waitForTimeout(500);
      });
      await step(ctx, page, "pr-board", async () => {
        await page.getByRole("button", { name: "Close research" }).click();
        // security review H1: let .mud-main-content's margin slide end before the click, so Playwright does not retry a moving target
        await waitQuiet(page);
        await page.getByRole("button", { name: "PR board", exact: true }).click();
        await page.mouse.move(0, 0); // security review H2: no hover left over from the click
        await page.locator(".mm-board").first().waitFor({ timeout: 10000 });
        // Not vacuous (security review R4b-3): the board must show the fixture's pull requests.
        await page.locator(".mm-board .mm-card .mm-pr-row").nth(9).waitFor({ timeout: 20000 });
        ctx.prRows = await page.locator(".mm-board .mm-card .mm-pr-row").count();
      });
      report.steps.at(-1).prRows = ctx.prRows ?? 0;
      await step(ctx, page, "pr-detail", async () => {
        const card = page.locator(".mm-board .mm-card").first();
        ctx.prOpened = (await card.getAttribute("aria-label")) ?? null;
        const reply = page.waitForResponse(r => new URL(r.url()).pathname === "/api/research/pr", { timeout: 20000 });
        await card.click();
        await page.mouse.move(0, 0); // security review H2: no hover left over from the click
        await reply;
        await page.locator(".mm-board").getByRole("button", { name: "Board", exact: true }).waitFor({ timeout: 10000 });
        await page.locator(".mm-board .mm-facts").waitFor({ timeout: 10000 });
      });
      report.steps.at(-1).prOpened = ctx.prOpened ?? null;
      await step(ctx, page, "connect", async () => {
        // Reached the way a reader reaches it: the MCP link in the nav (the static host has no deep-link fallback).
        await page.goto(root, { waitUntil: "load" });
        await page.locator(CANVAS).first().waitFor({ timeout: 60000 });
        await page.getByRole("link", { name: "Connect to Mud Maps over MCP" }).click();
        await page.locator(".mm-connect").first().waitFor({ timeout: 30000 });
        await waitQuiet(page);
        // The tool list is the one intended change; every other section is compared on its own (compare.py).
        const sections = page.locator(".mm-connect > div");
        const count = await sections.count();
        ctx.connect = [];
        for (let i = 0; i < count; i++) {
          const section = sections.nth(i);
          const heading = (await section.locator("h5, .mud-typography-h5").first().innerText().catch(() => "")).trim();
          const file = `${app}-${vp.name}-connect-section-${i}.png`;
          await settleFrames(page);
          await section.screenshot({ path: join(out, file), animations: "disabled", caret: "hide" });
          ctx.connect.push({ index: i, heading, text: (await section.innerText()).trim(), screenshot: file });
        }
      });
      report.steps.at(-1).sections = ctx.connect ?? [];
      await connectTabs(ctx, page, app);
      await context.close();
    }
  }
} finally {
  await browser.close();
}
report.finishedAt = new Date().toISOString();
report.blocked = [...new Set(report.blocked)];
report.unfixtured = [...new Set(report.unfixtured)];
report.unavailable = [...new Set(report.unavailable)];
writeFileSync(join(out, "report.json"), JSON.stringify(report, null, 1));
console.log(`page-parity: ${report.steps.length} steps, ${report.steps.filter(s => !s.ok).length} failed, written to ${out}`);
