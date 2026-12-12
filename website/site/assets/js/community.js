// Community page: the models and configs in catalog.json on the repository's "community" branch, read through the
// GitHub contents API (CSP connect-src allows only this site and api.github.com). Catalog text is shown with
// textContent only, and download addresses must pass safeDownloadUrl.
import { SITE } from "./config.js?v=266.2";
import { parseCatalog, decodeContents, filterEntries, gamesOf, formatSize } from "./catalog.js?v=266.2";

const $ = (sel, root = document) => root.querySelector(sel);
const CACHE_KEY = "whales:community-catalog";
const API = `https://api.github.com/repos/${SITE.repo}/contents/catalog.json?ref=refs/heads/${SITE.communityBranch}`;

const list = $("#community-list");
const status = $("#community-status");
const empty = $("#community-empty");
const filters = $("#community-filters");
const search = $("#community-search");
const kindBox = $("#community-kind");
const gameBox = $("#community-game");

let entries = [];
const cards = new Map();

/** { text } from GitHub or the saved copy, { missing: true } when there's no catalog yet. stale: GitHub couldn't be reached. */
async function loadCatalog() {
  let saved = null;
  try {
    saved = JSON.parse(localStorage.getItem(CACHE_KEY) || "null");
  } catch { /* storage blocked or corrupt */ }
  const usable = saved && typeof saved.time === "number" && (typeof saved.text === "string" || saved.missing === true);
  if (usable && Date.now() - saved.time < SITE.cacheMinutes * 60 * 1000) return { ...saved, stale: false };

  try {
    const res = await fetch(API, { headers: { Accept: "application/vnd.github+json" } });
    if (res.status === 404) {
      const answer = { time: Date.now(), missing: true };
      try { localStorage.setItem(CACHE_KEY, JSON.stringify(answer)); } catch { /* quota */ }
      return { ...answer, stale: false };
    }
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    const answer = await res.json();
    let text;
    if (answer && answer.encoding === "base64" && answer.content) {
      text = decodeContents(answer);
    } else {
      // The contents API leaves out files over 1 MB; the raw media type of the same address returns them
      const raw = await fetch(API, { headers: { Accept: "application/vnd.github.raw+json" } });
      if (!raw.ok) throw new Error(`HTTP ${raw.status}`);
      text = await raw.text();
    }
    const fresh = { time: Date.now(), text };
    try { localStorage.setItem(CACHE_KEY, JSON.stringify(fresh)); } catch { /* quota */ }
    return { ...fresh, stale: false };
  } catch (err) {
    if (usable && typeof saved.text === "string") return { ...saved, stale: true };
    throw err;
  }
}

function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

function icon(name) {
  const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
  svg.setAttribute("aria-hidden", "true");
  const use = document.createElementNS("http://www.w3.org/2000/svg", "use");
  use.setAttribute("href", `assets/img/icons.svg#${name}`);
  svg.append(use);
  return svg;
}

/** A copy button for the code block it is put in (the same behaviour as the site's static copy buttons). */
function copyButton(getText, label) {
  const btn = el("button", "copy-btn");
  btn.type = "button";
  btn.setAttribute("aria-label", label);
  const svg = icon("i-copy");
  btn.append(svg);
  let timer = 0;
  btn.addEventListener("click", async () => {
    clearTimeout(timer);
    const use = svg.firstChild;
    let ok = false;
    try {
      await navigator.clipboard.writeText(getText());
      ok = true;
    } catch {
      const range = document.createRange();
      range.selectNodeContents(btn.parentElement.querySelector("[data-copy-text]"));
      const sel = window.getSelection();
      sel.removeAllRanges();
      sel.addRange(range);
    }
    btn.classList.toggle("copied", ok);
    btn.setAttribute("aria-label", ok ? "Copied" : "Selected, press Ctrl+C to copy");
    use.setAttribute("href", `assets/img/icons.svg#${ok ? "i-check" : "i-copy"}`);
    timer = setTimeout(() => {
      btn.classList.remove("copied");
      btn.setAttribute("aria-label", label);
      use.setAttribute("href", "assets/img/icons.svg#i-copy");
    }, 1800);
  });
  return btn;
}

function card(entry, modelTitles) {
  const li = el("li", "card community-card");

  const head = el("div", "community-card-head");
  head.append(el("h3", "", entry.title));
  const tags = el("div", "tags");
  tags.append(el("span", "tag tag-accent", entry.kind === "model" ? "Model" : "Config"), el("span", "tag", entry.game));
  head.append(tags);
  li.append(head);

  if (entry.author) li.append(el("p", "by", `by ${entry.author}`));
  if (entry.description) li.append(el("p", "desc", entry.description));

  const facts = el("ul", "facts");
  const fact = (label, value) => {
    const item = el("li");
    item.append(el("b", "", label), document.createTextNode(` ${value}`));
    facts.append(item);
  };
  fact("Size", formatSize(entry.size));
  if (entry.kind === "model") {
    if (entry.dynamic) fact("Image size", "any");
    else if (entry.imageSize) fact("Image size", String(entry.imageSize));
    if (entry.classes.length) fact(entry.classes.length === 1 ? "Class" : "Classes", entry.classes.join(", "));
  } else if (entry.modelId && modelTitles.has(entry.modelId)) {
    fact("Made for", modelTitles.get(entry.modelId));
  }
  if (entry.minAppVersion) fact("Needs", `Whales ${entry.minAppVersion} or newer`);
  li.append(facts);

  const sha = el("div", "codeblock sha");
  sha.append(el("span", "prompt", "SHA-256 "));
  const hash = el("span", "", entry.sha256);
  hash.setAttribute("data-copy-text", "");
  sha.append(hash, copyButton(() => entry.sha256, `Copy the SHA-256 of ${entry.file}`));
  li.append(sha);

  const actions = el("div", "actions");
  const download = el("a", "btn btn-primary btn-sm");
  download.href = entry.url;
  download.rel = "noopener";
  download.append(icon("i-download"), document.createTextNode("Download"));
  download.setAttribute("aria-label", `Download ${entry.file}`);
  actions.append(download, el("span", "inapp", "In Whales (from v2.6.7): Models page → Community"));
  li.append(actions);
  return li;
}

function setStatus(text) {
  if (status) status.textContent = text;
}

/** "list": the cards and filters; "empty": nothing shared yet; "error": only the status line. */
function showState(state) {
  if (empty) empty.hidden = state !== "empty";
  if (filters) filters.hidden = state !== "list";
  if (list) list.hidden = state !== "list";
}

function readFilters() {
  return {
    kind: kindBox?.value || "",
    game: gameBox?.value || "",
    query: search?.value.trim() || "",
  };
}

function applyFilters() {
  const f = readFilters();
  const visible = new Set(filterEntries(entries, f).map((e) => e.id));
  for (const [id, node] of cards) node.hidden = !visible.has(id);

  const models = entries.filter((e) => e.kind === "model").length;
  const total = `${models} ${models === 1 ? "model" : "models"} and ${entries.length - models} ${entries.length - models === 1 ? "config" : "configs"}`;
  setStatus(visible.size === entries.length ? `${total}.` : visible.size === 0 ? "Nothing matches. Try another search or game." : `Showing ${visible.size} of ${total}.`);

  // Keep the filters in the address, so a filtered list can be shared
  const params = new URLSearchParams();
  if (f.query) params.set("q", f.query);
  if (f.kind) params.set("kind", f.kind);
  if (f.game) params.set("game", f.game);
  const query = params.toString();
  try { history.replaceState(null, "", query ? `?${query}` : location.pathname); } catch { /* file:// or sandboxed */ }
}

function render(text, stale, time) {
  let data;
  try {
    data = JSON.parse(text);
  } catch {
    data = null;
  }
  const result = parseCatalog(data);
  if (result.error) {
    showState("error");
    setStatus(result.schemaTooNew
      ? "The community list has a newer format than this page knows. Reload the page (Ctrl+F5) to get the new one."
      : "The community list couldn't be read. Try again later.");
    return;
  }
  if (result.skipped.length) console.warn("Community list: entries left out:", result.skipped);

  entries = result.entries.slice().sort((a, b) => a.title.localeCompare(b.title, "en", { sensitivity: "base" }));
  if (!entries.length) {
    showState("empty");
    setStatus("");
    return;
  }

  const modelTitles = new Map(entries.filter((e) => e.kind === "model").map((e) => [e.id, e.title]));
  cards.clear();
  list.replaceChildren(...entries.map((entry) => {
    const node = card(entry, modelTitles);
    cards.set(entry.id, node);
    return node;
  }));

  if (gameBox) {
    const keep = gameBox.value;
    const options = [new Option("All games", "")];
    for (const game of gamesOf(entries)) options.push(new Option(game, game));
    gameBox.replaceChildren(...options);
    gameBox.value = options.some((o) => o.value === keep) ? keep : "";
  }

  showState("list");
  applyFilters();
  if (stale) {
    const when = new Date(time).toLocaleString("en-GB", { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit" });
    setStatus(`${status?.textContent || ""} GitHub couldn't be reached, so this is the list from ${when}.`.trim());
  }
}

async function init() {
  if (!list || !SITE.repo || !/^[\w.-]+\/[\w.-]+$/.test(SITE.repo)) return;

  // Filters from the address (?q=...&kind=model&game=...)
  const params = new URLSearchParams(location.search);
  if (search && params.get("q")) search.value = params.get("q").slice(0, 100);
  if (kindBox && ["model", "config"].includes(params.get("kind"))) kindBox.value = params.get("kind");
  const wantedGame = params.get("game") || "";

  for (const control of [search, kindBox, gameBox]) control?.addEventListener("input", applyFilters);
  filters?.addEventListener("submit", (e) => e.preventDefault());

  setStatus("Loading the community list from GitHub...");
  try {
    const catalog = await loadCatalog();
    if (catalog.missing) {
      showState("empty");
      setStatus("");
      return;
    }
    if (gameBox && wantedGame) gameBox.replaceChildren(new Option("All games", ""), new Option(wantedGame, wantedGame));
    if (gameBox && wantedGame) gameBox.value = wantedGame;
    render(catalog.text, catalog.stale, catalog.time);
  } catch (err) {
    showState("error");
    setStatus(/HTTP (403|429)/.test(String(err))
      ? "GitHub is busy (it allows 60 lookups an hour per visitor). Try again in a few minutes."
      : "Couldn't reach GitHub to get the community list. Try again later.");
  }
}

init();
