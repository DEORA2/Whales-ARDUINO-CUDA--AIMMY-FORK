// ?v= changes whenever config.js or gpu.js changes (Cloudflare lets browsers keep JS for 4 hours)
import { SITE } from "./config.js?v=267";
import { recommendBuild, recommendationText } from "./gpu.js?v=2101";

document.documentElement.classList.add("js");

const $ = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => Array.from(root.querySelectorAll(sel));
const reduceMotion = window.matchMedia("(prefers-reduced-motion: reduce)");

// ---------- Header: background after scrolling, mobile menu ----------
function initHeader() {
  const header = $(".site-header");
  if (!header) return;

  const onScroll = () => header.classList.toggle("is-scrolled", window.scrollY > 8);
  onScroll();
  window.addEventListener("scroll", onScroll, { passive: true });

  const toggle = $(".nav-toggle", header);
  const links = $(".nav-links", header);
  if (!toggle || !links) return;

  const setOpen = (open) => {
    header.classList.toggle("menu-open", open);
    toggle.setAttribute("aria-expanded", String(open));
    toggle.setAttribute("aria-label", open ? "Close menu" : "Open menu");
    const use = $("use", toggle);
    if (use) use.setAttribute("href", `assets/img/icons.svg?v=280#${open ? "i-close" : "i-menu"}`);
    if (open) header.style.setProperty("--menu-links-h", `${links.offsetHeight}px`);
  };

  toggle.addEventListener("click", () => setOpen(!header.classList.contains("menu-open")));
  header.addEventListener("click", (e) => {
    if (e.target.closest(".nav-links a, .nav-cta a")) setOpen(false);
  });
  document.addEventListener("keydown", (e) => {
    if (e.key === "Escape" && header.classList.contains("menu-open")) {
      setOpen(false);
      toggle.focus();
    }
  });
  const wide = window.matchMedia("(min-width: 1181px)");
  const onWide = (e) => { if (e.matches) setOpen(false); };
  if (typeof wide.addEventListener === "function") wide.addEventListener("change", onWide);
  else wide.addListener?.(onWide);
}

// ---------- Highlight the nav link of the section in view ----------
function initScrollSpy() {
  const links = $$('.nav-links a[href^="#"]');
  if (!links.length || !("IntersectionObserver" in window)) return;
  const map = new Map();
  for (const a of links) {
    const section = document.getElementById(a.getAttribute("href").slice(1));
    if (section) map.set(section, a);
  }
  // Watch every section, so the highlight clears over sections that have no nav link (FAQ, credits).
  const observer = new IntersectionObserver((entries) => {
    for (const entry of entries) {
      if (!entry.isIntersecting) continue;
      for (const a of links) a.removeAttribute("aria-current");
      map.get(entry.target)?.setAttribute("aria-current", "true");
    }
  }, { rootMargin: "-45% 0px -50% 0px" });
  for (const section of $$("main section")) observer.observe(section);
}

// ---------- Docs: highlight the table-of-contents entry in view ----------
function initDocsToc() {
  const links = $$(".docs-toc a[href^='#']");
  if (!links.length || !("IntersectionObserver" in window)) return;
  const byId = new Map(links.map((a) => [a.getAttribute("href").slice(1), a]));
  const observer = new IntersectionObserver((entries) => {
    for (const entry of entries) {
      if (!entry.isIntersecting) continue;
      for (const a of links) a.classList.remove("is-active");
      byId.get(entry.target.id)?.classList.add("is-active");
    }
  }, { rootMargin: "-20% 0px -70% 0px" });
  for (const id of byId.keys()) {
    const section = document.getElementById(id);
    if (section) observer.observe(section);
  }
}

// ---------- Reveal on scroll ----------
function initReveal() {
  const items = $$(".reveal");
  if (!items.length) return;
  if (reduceMotion.matches || !("IntersectionObserver" in window)) {
    items.forEach((el) => el.classList.add("is-visible"));
    return;
  }
  const observer = new IntersectionObserver((entries) => {
    for (const entry of entries) {
      if (entry.isIntersecting) {
        entry.target.classList.add("is-visible");
        observer.unobserve(entry.target);
      }
    }
  }, { rootMargin: "0px 0px -8% 0px", threshold: 0.08 });
  items.forEach((el) => observer.observe(el));
}

// ---------- Pointer glow on feature cards ----------
function initCardGlow() {
  for (const card of $$(".feature")) {
    card.addEventListener("pointermove", (e) => {
      const r = card.getBoundingClientRect();
      card.style.setProperty("--mx", `${e.clientX - r.left}px`);
      card.style.setProperty("--my", `${e.clientY - r.top}px`);
    });
  }
}

// ---------- Hero spotlight follows the pointer; tour screenshot flattens when in view ----------
function initDepthEffects() {
  const hero = $(".hero");
  if (hero && !reduceMotion.matches) {
    hero.addEventListener("pointermove", (e) => {
      const r = hero.getBoundingClientRect();
      hero.style.setProperty("--hx", `${e.clientX - r.left}px`);
      hero.style.setProperty("--hy", `${e.clientY - r.top}px`);
    });
  }
  const tour = $(".tour");
  if (tour && "IntersectionObserver" in window) {
    new IntersectionObserver((entries) => {
      for (const entry of entries) tour.classList.toggle("is-flat", entry.isIntersecting);
    }, { threshold: 0.45 }).observe(tour);
  } else if (tour) {
    tour.classList.add("is-flat");
  }
}

// ---------- App tour tabs (WAI-ARIA tabs pattern) ----------
function initTabs() {
  const list = $('[role="tablist"]');
  if (!list) return;
  const tabs = $$('[role="tab"]', list);

  const select = (tab, focus) => {
    for (const t of tabs) {
      const selected = t === tab;
      t.setAttribute("aria-selected", String(selected));
      t.tabIndex = selected ? 0 : -1;
      const panel = document.getElementById(t.getAttribute("aria-controls"));
      if (panel) panel.hidden = !selected;
    }
    if (focus) tab.focus();
  };

  list.addEventListener("click", (e) => {
    const tab = e.target.closest('[role="tab"]');
    if (tab) select(tab, false);
  });
  list.addEventListener("keydown", (e) => {
    const i = tabs.indexOf(document.activeElement);
    if (i < 0) return;
    let next = -1;
    if (e.key === "ArrowDown" || e.key === "ArrowRight") next = (i + 1) % tabs.length;
    else if (e.key === "ArrowUp" || e.key === "ArrowLeft") next = (i - 1 + tabs.length) % tabs.length;
    else if (e.key === "Home") next = 0;
    else if (e.key === "End") next = tabs.length - 1;
    if (next >= 0) {
      e.preventDefault();
      select(tabs[next], true);
    }
  });
}

// ---------- Screenshot lightbox ----------
function initLightbox() {
  const dialog = $("#lightbox");
  if (!dialog || typeof dialog.showModal !== "function") return;
  // Created here rather than in the markup, where an <img> without a src would be invalid
  const img = document.createElement("img");
  img.alt = "";
  dialog.append(img);

  for (const btn of $$(".zoomable")) {
    btn.addEventListener("click", () => {
      const thumb = $("img", btn);
      img.src = btn.dataset.full;
      img.alt = thumb ? thumb.alt : "";
      dialog.showModal();
    });
  }
  // Click on the backdrop closes it
  dialog.addEventListener("click", (e) => {
    if (e.target === dialog) dialog.close();
  });
}

// ---------- Copy buttons ----------
function initCopy() {
  for (const btn of $$(".copy-btn")) {
    const label = btn.getAttribute("aria-label");
    const use = $("use", btn);
    let timer = 0;
    btn.addEventListener("click", async () => {
      const source = $("[data-copy-text]", btn.parentElement);
      if (!source) return;
      clearTimeout(timer);
      if (use) use.setAttribute("href", "assets/img/icons.svg?v=280#i-copy");
      const text = source.textContent.trim();
      let ok = false;
      try {
        await navigator.clipboard.writeText(text);
        ok = true;
      } catch {
        // Clipboard API needs HTTPS (or localhost); fall back to selecting the text.
        const range = document.createRange();
        range.selectNodeContents(source);
        const sel = window.getSelection();
        sel.removeAllRanges();
        sel.addRange(range);
      }
      btn.classList.toggle("copied", ok);
      btn.setAttribute("aria-label", ok ? "Copied" : "Selected, press Ctrl+C to copy");
      if (ok && use) use.setAttribute("href", "assets/img/icons.svg?v=280#i-check");
      timer = setTimeout(() => {
        btn.classList.remove("copied");
        btn.setAttribute("aria-label", label);
        if (use) use.setAttribute("href", "assets/img/icons.svg?v=280#i-copy");
      }, 1800);
    });
  }
}

// ---------- Optional Discord link ----------
function initDiscord() {
  if (!SITE.discordUrl) return;
  for (const a of $$("[data-discord]")) {
    a.href = SITE.discordUrl;
    a.hidden = false;
  }
  for (const li of $$("[data-discord-item]")) li.hidden = false;
}

// ---------- Live release data from the GitHub API ----------
const API = "https://api.github.com";

/** Returns { data, fresh }. fresh is false when the answer is an expired cache entry used because GitHub couldn't be reached.
 *  outdated(data) says a saved answer is known to be behind (the page itself shows something newer): GitHub is asked again
 *  even before the saved answer expires. */
async function cachedJson(url, outdated = () => false) {
  const key = `whales:${url}`;
  const maxAge = SITE.cacheMinutes * 60 * 1000;
  let cached = null;
  try {
    cached = JSON.parse(localStorage.getItem(key) || "null");
  } catch { /* storage blocked or corrupt */ }
  const hasCache = cached && typeof cached.time === "number" && "data" in cached;
  if (hasCache && Date.now() - cached.time < maxAge && !outdated(cached.data)) return { data: cached.data, fresh: true };

  try {
    const res = await fetch(url, { headers: { Accept: "application/vnd.github+json" } });
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    const data = await res.json();
    try { localStorage.setItem(key, JSON.stringify({ time: Date.now(), data })); } catch { /* quota */ }
    return { data, fresh: true };
  } catch (err) {
    // Rate-limited or offline: the caller decides whether an expired answer is still newer than the page.
    if (hasCache) return { data: cached.data, fresh: false };
    throw err;
  }
}

/** "v2.6.1" -> [2, 6, 1]; null when it isn't a version. */
function parseVersion(text) {
  const m = /^v?(\d+(?:\.\d+)*)$/i.exec(String(text || "").trim());
  return m ? m[1].split(".").map(Number) : null;
}
function compareVersions(a, b) {
  for (let i = 0; i < Math.max(a.length, b.length); i++) {
    const d = (a[i] || 0) - (b[i] || 0);
    if (d) return d;
  }
  return 0;
}

// Only version tags: other releases in the repository aren't Whales releases
const isRelease = (r) => r && typeof r.tag_name === "string" && typeof r.html_url === "string" && Array.isArray(r.assets) &&
  parseVersion(r.tag_name) !== null;
const safeGitHubUrl = (u) => {
  try {
    const url = new URL(u);
    return url.protocol === "https:" && (url.hostname === "github.com" || url.hostname.endsWith(".githubusercontent.com")) ? url.href : null;
  } catch { return null; }
};

function formatSize(bytes) {
  if (!Number.isFinite(bytes) || bytes <= 0) return null;
  const mb = bytes / (1024 * 1024);
  return mb >= 10 ? `${Math.round(mb)} MB` : `${mb.toFixed(1)} MB`;
}
function formatCount(n) {
  if (!Number.isFinite(n) || n < 0) return null;
  return `${n.toLocaleString("en")} download${n === 1 ? "" : "s"}`;
}
function formatDate(iso) {
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return "";
  return d.toLocaleDateString("en-GB", { day: "numeric", month: "short", year: "numeric" });
}

// Short highlights for known versions (from the README); other releases show their GitHub title.
const HIGHLIGHTS = {
  "v2.10.1": "An audio radar that shows where gunfire and footsteps in the game's sound come from, the CUDA build on CUDA 13 with every common layer on the graphics card, capture on the GPU, and no more silent fallback to the CPU.",
  "v2.10.0": "Three columns with every feature on the tab it belongs to, your own crosshair that the model never sees, and game profiles that load a config and model when you switch games.",
  "v2.9.0": "A new Sensitivity scale: around 0.70 the aim locks on, from 0.90 it trails like a person (re-adjust yours after updating). Smoother on target, and steadier tracking in long sessions when the frame rate drops.",
  "v2.8.1": "Pose and OBB models whose metadata was stripped load correctly: their keypoints and rotation angle are no longer read as hundreds of extra classes.",
  "v2.8.0": "A phone remote: your phone shows live status and switches aim assist, the model and configs, and moves Quick tune. YOLO26 loads in every export mode, and OBB models aim at the box around the rotated one.",
  "v2.7.0": "Scan size for any model, fixed-size ones too, config share codes to swap configs with a short code, TensorRT optimizes new models in the background while CUDA runs them, and a hotkey label and sound.",
  "v2.6.9": "Detection runs on one thread, so TensorRT and CUDA memory no longer piles up per thread, an error in a frame no longer closes Whales, and the TensorRT row says when it's set up.",
  "v2.6.8": "Set up TensorRT downloads and installs TensorRT for you, and RP2350 boards work on real hardware: a new RP2350 (Raw HID) device type, a board list, and firmware 1.1 that works with more mice.",
  "v2.6.7": "Pick the graphics card and engine (TensorRT FP16 in the CUDA build), benchmark your models on every engine, and a Performance page with live detection speed. Also a custom movement path, exclusion zones, a reactive FOV ring and Update later.",
  "v2.6.6": "Set it all up finds your board on any COM port, reads every interface of your mouse (receivers with a keyboard interface first work now), and ends with Raw HID. With no Arduino software, Whales sets up the full Arduino IDE.",
  "v2.6.5": "The Arduino sketch builder installs its libraries, and Arduino's tools if you have none, and Set it all up needs only one move of your mouse.",
  "v2.6.4": "Switch between the CUDA and DirectML builds any time from Settings, and an animated start-up with a water splash.",
  "v2.6.3": "A DirectML build for any DirectX 12 graphics card, next to the CUDA one, and a new update window that asks which build to install.",
  "v2.6.2": "CUDA setup on launch: Whales finds CUDA 12 and cuDNN 9 or installs them for you. Community model and config downloads work again.",
  "v2.6.1": "RP2350 setup (in testing), Set it all up for the Arduino sketch builder, a basic sketch that works with any mouse, and animated board pictures.",
  "v2.6.0": "Live view, much lower CPU use, faster detection.",
  "v2.5.9": "Arduino (Raw HID) device option and the built-in sketch builder.",
  "v2.5.8": "Fresher aim, less GPU work (the model only runs on new frames), small app-only updates.",
  "v2.5.7": "Switchable Simple layout.",
};

function releaseSummary(r) {
  if (HIGHLIGHTS[r.tag_name]) return HIGHLIGHTS[r.tag_name];
  const name = (r.name || "").trim();
  // Titles look like "v2.6.1: RP2350 setup ..."; drop the version prefix.
  const stripped = name.replace(/^v?\d+(\.\d+)*\s*[:\-–]\s*/i, "");
  return stripped || "See the release notes on GitHub.";
}

function setText(sel, text) {
  for (const el of $$(sel)) el.textContent = text;
}

// ---------- Build recommendation (download section) ----------
// Set once by initBuildRecommendation; applyLatest reads it so the live release data keeps the recommended build in the hero.
let recommended = null;
// The latest release's CUDA and DirectML zips, once GitHub has answered
const latestAssets = { full: null, dml: null };

const heroUsesDirectML = () => recommended?.build === "directml" && recommended.confident;

/** The hero download button and the line under it, for the recommended build (CUDA unless DirectML is a firm recommendation). */
function fillHero() {
  const dml = heroUsesDirectML();
  const asset = dml ? latestAssets.dml : latestAssets.full;
  const url = asset ? safeGitHubUrl(asset.browser_download_url) : null;
  const fallback = dml ? $("[data-asset-dml-link]")?.href : null;
  for (const a of $$("[data-download-full]")) if (url || fallback) a.href = url || fallback;
  if (!dml && !asset) return;

  setText("[data-hero-build]", dml ? "DirectML" : "CUDA");
  const size = (asset && formatSize(asset.size)) || $(dml ? "[data-asset-dml-size]" : "[data-asset-full-size]")?.textContent.trim();
  const meta = $("[data-hero-meta]");
  if (meta && size) meta.textContent = dml ? `Windows 10 / 11, 64-bit. DirectML build for your graphics card, ${size}.` : `Windows 10 / 11, 64-bit. CUDA build for NVIDIA, ${size}.`;
  const alt = $("[data-hero-alt]");
  if (alt && dml) {
    const link = document.createElement("a");
    link.href = "#downloads";
    link.textContent = "CUDA build";
    // An NVIDIA card the CUDA build can't run is sent to DirectML too: the CUDA build is only for newer ones
    const question = recommended.reason === "old-nvidia" ? "NVIDIA GTX 16, RTX 20 or newer card? Get the " : "NVIDIA card? Get the ";
    alt.replaceChildren(question, link, ".");
  }
}

function initBuildRecommendation() {
  if (!$("#downloads")) return;
  recommended = recommendBuild();
  const text = recommendationText(recommended);
  const row = $("[data-build-reco-row]");
  if (!text || !row) return;
  setText("[data-build-reco]", text);
  row.hidden = false;
  // A firm recommendation marks its download; an integrated GPU only gets the line above
  if (recommended.confident) {
    for (const tag of $$(`[data-reco-tag="${recommended.build === "cuda" ? "full" : "dml"}"]`)) tag.hidden = false;
  }
  if (heroUsesDirectML()) fillHero();
}

function applyLatest(latest) {
  const version = latest.tag_name;
  setText("[data-version]", version);

  const page = safeGitHubUrl(latest.html_url);
  const title = (latest.name || version).trim();
  for (const a of $$("[data-release-link]")) if (page) a.href = page;
  setText("[data-release-title]", title.length > 72 ? `${title.slice(0, 70).trimEnd()}…` : title);

  const full = latest.assets.find((a) => SITE.fullAssetPattern.test(a.name));
  const app = latest.assets.find((a) => SITE.appOnlyAssetPattern.test(a.name));
  const dml = SITE.directmlAssetPattern ? latest.assets.find((a) => SITE.directmlAssetPattern.test(a.name)) : null;

  const fill = (asset, prefix) => {
    if (!asset) return;
    const url = safeGitHubUrl(asset.browser_download_url);
    setText(`[data-asset-${prefix}-name]`, asset.name);
    if (prefix === "full" || prefix === "dml") setText(`[data-asset-${prefix}-label]`, asset.name);
    const size = formatSize(asset.size);
    if (size) setText(`[data-asset-${prefix}-size]`, size);
    const count = formatCount(asset.download_count);
    for (const el of $$(`[data-asset-${prefix}-count]`)) {
      if (count) { el.textContent = count; el.hidden = false; }
    }
    if (url) for (const a of $$(`[data-asset-${prefix}-link]`)) a.href = url;
  };
  fill(full, "full");
  fill(app, "app");
  fill(dml, "dml");

  latestAssets.full = full || null;
  latestAssets.dml = dml || null;
  fillHero();
}

function renderReleases(releases, fresh) {
  const list = $("#release-list");
  if (!list) return;
  const items = releases.filter((r) => isRelease(r) && !r.draft).slice(0, SITE.changelogCount);
  if (!items.length) return;

  const latestTag = items.find((r) => !r.prerelease)?.tag_name;
  list.replaceChildren(...items.map((r) => {
    const li = document.createElement("li");
    li.className = `release${r.tag_name === latestTag ? " latest" : ""}`;
    const card = document.createElement("div");
    card.className = "card release-card";
    const top = document.createElement("div");
    top.className = "release-top";

    const ver = document.createElement("a");
    ver.className = "ver";
    ver.textContent = r.tag_name;
    const url = safeGitHubUrl(r.html_url);
    if (url) { ver.href = url; ver.rel = "noopener"; }
    top.append(ver);

    if (r.tag_name === latestTag) {
      const tag = document.createElement("span");
      tag.className = "tag tag-accent";
      tag.textContent = "Latest";
      top.append(tag);
    } else if (r.prerelease) {
      const tag = document.createElement("span");
      tag.className = "tag tag-warn";
      tag.textContent = "Pre-release";
      top.append(tag);
    }

    const total = r.assets.reduce((s, a) => s + (Number.isFinite(a.download_count) ? a.download_count : 0), 0);
    const date = document.createElement("span");
    date.className = "date";
    const when = formatDate(r.published_at || r.created_at);
    date.textContent = total > 0 ? `${when} · ${formatCount(total)}` : when;
    top.append(date);

    const p = document.createElement("p");
    p.textContent = releaseSummary(r);
    card.append(top, p);
    li.append(card);
    return li;
  }));
  const source = $("#release-source");
  if (source) source.textContent = fresh ? "Live from GitHub Releases." : "From an earlier GitHub answer; GitHub couldn't be reached just now.";
}

async function initLiveReleases() {
  if (!SITE.repo || !/^[\w.-]+\/[\w.-]+$/.test(SITE.repo)) return;
  // The version built into the page, read before anything overwrites it
  const builtIn = parseVersion($("[data-version]")?.textContent);
  const latestOf = (releases) => Array.isArray(releases) ? releases.find((r) => isRelease(r) && !r.draft && !r.prerelease) : undefined;
  // A list whose latest release is older than the page's own version is behind: saved in this browser before a release,
  // or GitHub hasn't listed the new one yet. It's asked for again, and never replaces what the page shows.
  const behind = (releases) => {
    if (!builtIn) return false;
    const version = parseVersion(latestOf(releases)?.tag_name);
    return !version || compareVersions(version, builtIn) < 0;
  };
  try {
    const { data: releases, fresh } = await cachedJson(`${API}/repos/${SITE.repo}/releases?per_page=${Math.max(SITE.changelogCount, 10)}`, behind);
    if (!Array.isArray(releases) || behind(releases)) return;
    const latest = latestOf(releases);
    if (latest) applyLatest(latest);
    renderReleases(releases, fresh);
  } catch {
    // Keep the built-in content; it is accurate as of the last site update.
  }
}

// ---------- Pause control for moving content (marquee, hero and lab canvases) ----------
const MOTION_KEY = "whales:motion-paused";

function initMotionToggle() {
  const root = document.documentElement;
  let paused = false;
  try { paused = localStorage.getItem(MOTION_KEY) === "1"; } catch { /* storage blocked */ }

  const apply = () => {
    root.classList.toggle("motion-paused", paused);
    for (const btn of $$("[data-motion-toggle]")) {
      btn.setAttribute("aria-pressed", String(paused));
      const text = $("span", btn);
      if (text) text.textContent = paused ? "Play animations" : "Pause animations";
      const use = $("use", btn);
      if (use) use.setAttribute("href", `assets/img/icons.svg?v=280#${paused ? "i-play" : "i-pause"}`);
    }
    document.dispatchEvent(new CustomEvent("whales:motion", { detail: { paused } }));
  };

  for (const btn of $$("[data-motion-toggle]")) {
    btn.addEventListener("click", () => {
      paused = !paused;
      try { localStorage.setItem(MOTION_KEY, paused ? "1" : "0"); } catch { /* storage blocked */ }
      apply();
    });
  }
  apply();
}

// Reveal first: once the "js" class is set, .reveal content stays hidden until it runs. Each init is isolated so
// one failing feature can't stop the others. The build recommendation comes before the live release data reads it.
for (const init of [initReveal, initMotionToggle, initHeader, initScrollSpy, initDocsToc, initCardGlow, initDepthEffects,
  initTabs, initLightbox, initCopy, initDiscord, initBuildRecommendation]) {
  try {
    init();
  } catch (err) {
    console.error(err);
  }
}
if (document.getElementById("release-list") || document.querySelector("[data-version]")) initLiveReleases();
