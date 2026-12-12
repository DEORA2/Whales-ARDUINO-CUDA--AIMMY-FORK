// The community catalog (catalog.json on the repository's "community" branch): reading it and checking every entry
// before the page shows it. The same rules as Whales' Aimmy2/Other/CommunityCatalog.cs; unknown fields are ignored.

export const SUPPORTED_SCHEMA = 1;
export const MAX_BYTES = { model: 512 * 1024 * 1024, config: 256 * 1024 };
export const MAX_CATALOG_BYTES = 2 * 1024 * 1024;
export const MAX_ENTRIES = 2000;
export const ALLOWED_HOSTS = ["github.com", "raw.githubusercontent.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"];

const EXTENSION = { model: ".onnx", config: ".cfg" };
const ID = /^[a-z0-9][a-z0-9-]{0,63}$/;
const VERSION = /^v?\d{1,5}(\.\d{1,5}){0,3}$/i;
const RESERVED = /^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(\..*)?$/i;
const INVALID_CHARS = /[<>:"/\\|?*\u0000-\u001f]/;

/** One line of display text: control and invisible formatting characters and runs of white space become one space, cut to max characters. */
export function clean(text, max) {
  if (typeof text !== "string") return "";
  let out = text.replace(/[\s\p{Cc}\p{Cf}]+/gu, " ").trim();
  if (out.length > max) out = out.slice(0, max).trimEnd();
  // Don't leave half of a surrogate pair at the cut
  if (/[\uD800-\uDBFF]$/.test(out)) out = out.slice(0, -1);
  return out;
}

/** A plain file name Windows can save: no folders, no characters Windows refuses, no device names, no trailing dot or space. */
export function isSafeFileName(name) {
  if (typeof name !== "string" || !name.trim() || name.length > 120) return false;
  if (INVALID_CHARS.test(name) || name !== name.trim() || name.endsWith(".")) return false;
  if (name === "." || name === ".." || RESERVED.test(name)) return false;
  const dot = name.lastIndexOf(".");
  return (dot > 0 ? name.slice(0, dot) : name).trim().length > 0;
}

export function isFileFor(name, kind) {
  const ext = EXTENSION[kind];
  return !!ext && isSafeFileName(name) && name.toLowerCase().endsWith(ext) && name.length > ext.length;
}

/** The address when it is https on the default port, without a user name, on an allowed GitHub host; otherwise null. */
export function safeDownloadUrl(text) {
  if (typeof text !== "string") return null;
  try {
    const url = new URL(text);
    if (url.protocol !== "https:" || url.port !== "" || url.username || url.password) return null;
    return ALLOWED_HOSTS.includes(url.hostname.toLowerCase()) ? url.href : null;
  } catch {
    return null;
  }
}

/** The text of a GitHub contents API answer (base64). Throws when it isn't one. */
export function decodeContents(answer) {
  if (!answer || answer.encoding !== "base64" || typeof answer.content !== "string") throw new Error("not-base64");
  const binary = atob(answer.content.replace(/\s/g, ""));
  if (binary.length > MAX_CATALOG_BYTES) throw new Error("too-big");
  const bytes = Uint8Array.from(binary, (ch) => ch.charCodeAt(0));
  return new TextDecoder("utf-8").decode(bytes).replace(/^﻿/, "");
}

function whole(value) {
  return typeof value === "number" && Number.isSafeInteger(value) ? value : null;
}

/** Checks one entry: [entry, null] or [null, why it can't be shown]. */
function readEntry(e) {
  if (!e || typeof e !== "object" || Array.isArray(e)) return [null, "not an object"];
  if (typeof e.id !== "string" || !ID.test(e.id)) return [null, "id must be 1-64 lowercase letters, digits or dashes"];
  const kind = typeof e.kind === "string" ? e.kind.toLowerCase() : "";
  if (kind !== "model" && kind !== "config") return [null, 'kind must be "model" or "config"'];
  if (!isFileFor(e.file, kind)) return [null, `file must be a plain ${EXTENSION[kind]} file name`];
  const title = clean(e.title, 80);
  if (!title) return [null, "no title"];
  const game = clean(e.game, 60);
  if (!game) return [null, "no game"];
  const size = whole(e.size);
  if (size === null || size <= 0 || size > MAX_BYTES[kind]) return [null, "size is out of range"];
  if (typeof e.sha256 !== "string" || !/^[0-9a-f]{64}$/i.test(e.sha256)) return [null, "sha256 must be 64 hex characters"];
  const url = safeDownloadUrl(e.url);
  if (!url) return [null, "url must be an https GitHub address"];
  let minAppVersion = null;
  if (e.minAppVersion !== undefined && e.minAppVersion !== null) {
    if (typeof e.minAppVersion !== "string" || !VERSION.test(e.minAppVersion.trim())) return [null, "minAppVersion isn't a version"];
    minAppVersion = e.minAppVersion.trim().replace(/^v/i, "");
  }

  let imageSize = null, dynamic = false, classes = [];
  if (kind === "model" && e.model && typeof e.model === "object" && !Array.isArray(e.model)) {
    const px = whole(e.model.imageSize);
    if (px !== null && px >= 32 && px <= 4096 && px % 32 === 0) imageSize = px;
    dynamic = e.model.dynamic === true;
    if (Array.isArray(e.model.classes)) classes = e.model.classes.filter((c) => typeof c === "string").map((c) => clean(c, 40)).filter(Boolean).slice(0, 80);
  }
  let modelId = null;
  if (kind === "config" && e.config && typeof e.config === "object" && typeof e.config.modelId === "string" && ID.test(e.config.modelId)) modelId = e.config.modelId;

  return [{
    id: e.id, kind, file: e.file, title, game,
    author: clean(e.author, 60),
    description: clean(e.description, 600),
    size, sha256: e.sha256.toLowerCase(), url, minAppVersion, imageSize, dynamic, classes, modelId,
  }, null];
}

/** { entries, skipped, error, schemaTooNew, updated } for the parsed catalog JSON. */
export function parseCatalog(data) {
  const fail = (error, schemaTooNew = false) => ({ entries: [], skipped: [], error, schemaTooNew, updated: null });
  if (!data || typeof data !== "object" || Array.isArray(data) || !Number.isInteger(data.schema) || data.schema < 1) return fail("not-a-catalog");
  if (data.schema > SUPPORTED_SCHEMA) return fail("schema-too-new", true);
  if (!Array.isArray(data.entries)) return fail("no-entries");

  const entries = [], skipped = [];
  const ids = new Set(), files = new Set();
  data.entries.slice(0, MAX_ENTRIES).forEach((raw, index) => {
    const label = raw && typeof raw.id === "string" && ID.test(raw.id) ? raw.id : `#${index + 1}`;
    let [entry, problem] = readEntry(raw);
    if (entry && ids.has(entry.id)) [entry, problem] = [null, "another entry has the same id"];
    if (entry && files.has(`${entry.kind}/${entry.file.toLowerCase()}`)) [entry, problem] = [null, "another entry has the same file name"];
    if (!entry) { skipped.push(`${label}: ${problem}`); return; }
    ids.add(entry.id);
    files.add(`${entry.kind}/${entry.file.toLowerCase()}`);
    entries.push(entry);
  });
  if (data.entries.length > MAX_ENTRIES) skipped.push(`Entries after the first ${MAX_ENTRIES} were left out.`);

  const updated = typeof data.updated === "string" && !Number.isNaN(Date.parse(data.updated)) ? data.updated : null;
  return { entries, skipped, error: null, schemaTooNew: false, updated };
}

/** Entries of kind ("model", "config" or "" for both) for game ("" for any) whose text contains every word of query. */
export function filterEntries(entries, { kind = "", game = "", query = "" } = {}) {
  const words = String(query).toLowerCase().split(/\s+/).filter(Boolean);
  const g = String(game).toLowerCase();
  return entries.filter((e) => {
    if (kind && e.kind !== kind) return false;
    if (g && e.game.toLowerCase() !== g) return false;
    const text = `${e.title}\n${e.game}\n${e.author}\n${e.description}\n${e.file}`.toLowerCase();
    return words.every((w) => text.includes(w));
  });
}

/** Every game once (ignoring case), A to Z. */
export function gamesOf(entries) {
  const seen = new Map();
  for (const e of entries) if (!seen.has(e.game.toLowerCase())) seen.set(e.game.toLowerCase(), e.game);
  return [...seen.values()].sort((a, b) => a.localeCompare(b, "en", { sensitivity: "base" }));
}

export function formatSize(bytes) {
  if (!Number.isFinite(bytes) || bytes <= 0) return "";
  if (bytes >= 10 * 1024 * 1024) return `${Math.round(bytes / (1024 * 1024))} MB`;
  if (bytes >= 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  if (bytes >= 1024) return `${Math.round(bytes / 1024)} KB`;
  return `${bytes} bytes`;
}
