// Whales config share codes.
//   POST /api/configs          {"name": "...", "settings": {...}}  ->  201 {"code": "ABCD-EFGH", "name": "..."}
//   GET  /api/configs/ABCD-EFGH                                      ->  200 {"code", "name", "settings", "created"}
// Storage: the D1 database bound as DB (schema.sql). Secret IP_SALT keys the hash of the uploader's IP, which is
// kept only to count uploads for the limits below; the IP itself is never stored.
// Whales cleans every downloaded config itself (device, port, capture and display settings are dropped), so this
// only checks shape and size.

const CODE_ALPHABET = "23456789ABCDEFGHJKMNPQRSTVWXYZ"; // no 0 1 I L O U: nothing to mistype
const CODE_LENGTH = 8;
// A real Whales config is about 30 settings and 1-2 KB: the caps keep junk no bigger than that
const MAX_BODY_BYTES = 8 * 1024;
const MAX_NAME_LENGTH = 60;
const MAX_SETTINGS = 80;
const MAX_KEY_LENGTH = 64;
const MAX_TEXT_LENGTH = 200;
const LONG_TEXT_KEYS = new Set(["Exclusion Zones", "Custom Path"]); // text with a format of their own
const MAX_LONG_TEXT_LENGTH = 4096;
const PER_UPLOADER_PER_HOUR = 10;
const PER_UPLOADER_PER_DAY = 30;
const ALL_UPLOADS_PER_DAY = 2000;       // 2 rows written each: well inside D1's free 100,000 a day
const ALL_BYTES_PER_DAY = 4_000_000;
const MAX_STORED_BYTES = 400_000_000;  // a free D1 database stops at 500 MB: uploads stop first, codes keep working
const HOUR_MS = 3_600_000;
const DAY_MS = 24 * HOUR_MS;

export default {
  async fetch(request, env) {
    try {
      return await route(request, env);
    } catch (err) {
      console.error(err && err.stack ? err.stack : err);
      return reply(500, { error: "The config server had a problem. Try again in a minute." });
    }
  },
};

async function route(request, env) {
  const path = new URL(request.url).pathname.replace(/\/+$/, "");
  if (path === "/api/configs") {
    if (request.method !== "POST") return reply(405, { error: "Share a config with POST." }, { Allow: "POST" });
    return upload(request, env);
  }
  const match = path.match(/^\/api\/configs\/([^/]{1,32})$/);
  if (match) {
    if (request.method !== "GET" && request.method !== "HEAD") return reply(405, { error: "Get a config with GET." }, { Allow: "GET, HEAD" });
    return download(match[1], env);
  }
  return reply(404, { error: "Not found." });
}

// ---- download ------------------------------------------------------------------------------------------------

async function download(rawCode, env) {
  const code = normalizeCode(safeDecode(rawCode));
  if (!code) return reply(404, { error: "No config has that code. Check it and try again." });

  const row = await env.DB.prepare("SELECT name, settings, created FROM configs WHERE code = ?").bind(code).first();
  if (!row) return reply(404, { error: "No config has that code. Check it and try again." });

  return reply(200, {
    code: formatCode(code),
    name: row.name,
    settings: JSON.parse(row.settings),
    created: new Date(row.created).toISOString(),
  }, { "Cache-Control": "public, max-age=3600" }); // a code's config never changes
}

/** Upper case, without spaces and dashes; null unless it's 8 characters of the code alphabet. */
export function normalizeCode(text) {
  if (typeof text !== "string") return null;
  const code = text.toUpperCase().replace(/[\s-]/g, "");
  if (code.length !== CODE_LENGTH) return null;
  for (const ch of code) if (!CODE_ALPHABET.includes(ch)) return null;
  return code;
}

export const formatCode = (code) => `${code.slice(0, 4)}-${code.slice(4)}`;

function safeDecode(text) {
  try { return decodeURIComponent(text); } catch { return ""; }
}

// ---- upload --------------------------------------------------------------------------------------------------

async function upload(request, env) {
  if (!env.IP_SALT) return reply(500, { error: "The config server isn't set up yet." });

  // Whales sends JSON and no Origin. This also stops web pages from posting here through their visitors' browsers
  // (a JSON body makes the browser ask first, and this API never allows that).
  const type = (request.headers.get("Content-Type") || "").split(";")[0].trim().toLowerCase();
  if (type !== "application/json" || request.headers.has("Origin")) return reply(415, { error: "That isn't a Whales config." });

  const declared = Number(request.headers.get("Content-Length"));
  if (Number.isFinite(declared) && declared > MAX_BODY_BYTES) return tooBig();
  const body = await readCapped(request, MAX_BODY_BYTES);
  if (body === null) return tooBig();

  let parsed;
  try { parsed = JSON.parse(new TextDecoder("utf-8", { fatal: true }).decode(body)); }
  catch { return reply(400, { error: "That isn't a Whales config." }); }

  const checked = checkUpload(parsed);
  if (checked.error) return reply(400, { error: checked.error });

  const now = Date.now();
  const uploader = await uploaderKey(limitKey(request.headers.get("CF-Connecting-IP") || "unknown"), env.IP_SALT);
  const settingsJson = JSON.stringify(checked.settings);
  const size = new TextEncoder().encode(settingsJson).byteLength + new TextEncoder().encode(checked.name).byteLength;
  const day = new Date(now).toISOString().slice(0, 10);

  // Checked first only for a clear message: the INSERT below enforces the same limits in one step, so requests
  // arriving together can't all pass a check before any of them is counted
  const limited = await rateLimit(env, uploader, now, day, size);
  if (limited) return limited;

  for (let attempt = 0; attempt < 5; attempt++) {
    const code = randomCode();
    try {
      const [inserted] = await env.DB.batch([
        env.DB.prepare(
          `INSERT INTO configs (code, name, settings, created, uploader)
           SELECT ?1, ?2, ?3, ?4, ?5
           WHERE (SELECT COUNT(*) FROM (SELECT 1 FROM configs WHERE uploader = ?5 AND created > ?6 LIMIT ?8)) < ?8
             AND (SELECT COUNT(*) FROM (SELECT 1 FROM configs WHERE uploader = ?5 AND created > ?7 LIMIT ?9)) < ?9
             AND COALESCE((SELECT uploads FROM upload_days WHERE day = ?10), 0) < ?11
             AND COALESCE((SELECT bytes FROM upload_days WHERE day = ?10), 0) + ?12 <= ?13
             AND COALESCE((SELECT SUM(bytes) FROM upload_days), 0) + ?12 <= ?14`)
          .bind(code, checked.name, settingsJson, now, uploader, now - HOUR_MS, now - DAY_MS,
                PER_UPLOADER_PER_HOUR, PER_UPLOADER_PER_DAY, day, ALL_UPLOADS_PER_DAY, size, ALL_BYTES_PER_DAY, MAX_STORED_BYTES),
        // Counted only when the config above was stored (changes() is that INSERT's row count)
        env.DB.prepare(
          `INSERT INTO upload_days (day, uploads, bytes) SELECT ?1, 1, ?2 WHERE changes() = 1
           ON CONFLICT(day) DO UPDATE SET uploads = uploads + 1, bytes = bytes + excluded.bytes`)
          .bind(day, size),
      ]);
      if (!inserted.meta || !inserted.meta.changes) {
        return (await rateLimit(env, uploader, now, day, size)) ||
          reply(429, { error: "A lot of codes are being made right now. Try again in a minute." }, { "Retry-After": "60" });
      }
      return reply(201, { code: formatCode(code), name: checked.name });
    } catch (err) {
      // Another config already has this code: draw again (1 in ~6.6e11 per existing code)
      if (!/UNIQUE|constraint/i.test(String(err && err.message))) throw err;
    }
  }
  return reply(503, { error: "Couldn't make a free code. Try again." });
}

/** What the upload limits count: the IP, or for IPv6 its /64 (one connection usually gets a whole /64). */
export function limitKey(ip) {
  if (!ip.includes(":")) return ip;
  const last = ip.slice(ip.lastIndexOf(":") + 1);
  if (last.includes(".")) return last;                      // IPv4 written as IPv6 (::ffff:1.2.3.4)
  const [head, tail = ""] = ip.split("::");
  const front = head ? head.split(":") : [], back = tail ? tail.split(":") : [];
  const groups = [...front, ...Array(Math.max(0, 8 - front.length - back.length)).fill("0"), ...back];
  const prefix = groups.slice(0, 4).map((g) => parseInt(g, 16));
  return prefix.length === 4 && prefix.every((n) => Number.isInteger(n) && n >= 0 && n <= 0xffff)
    ? prefix.map((n) => n.toString(16)).join(":") + "::/64"
    : ip;
}

/** The name and settings to store, or {error}: a name, and settings of numbers and one-line text only. */
export function checkUpload(value) {
  if (!value || typeof value !== "object" || Array.isArray(value)) return { error: "That isn't a Whales config." };

  const name = typeof value.name === "string" ? cleanText(value.name).slice(0, MAX_NAME_LENGTH).trim() : "";
  if (!name) return { error: "The config needs a name." };

  const settings = value.settings;
  if (!settings || typeof settings !== "object" || Array.isArray(settings)) return { error: "That isn't a Whales config." };
  const keys = Object.keys(settings);
  if (keys.length === 0) return { error: "The config has no settings." };
  if (keys.length > MAX_SETTINGS) return { error: "That's more settings than a Whales config has." };

  const clean = Object.create(null); // "__proto__" from JSON is then an ordinary key, like any other
  for (const key of keys) {
    if (key.length === 0 || key.length > MAX_KEY_LENGTH || cleanText(key) !== key) return { error: "A setting has a name Whales doesn't use." };
    const v = settings[key];
    if (typeof v === "number") {
      if (!Number.isFinite(v)) return { error: `${key} isn't a number Whales can use.` };
      clean[key] = v;
    } else if (typeof v === "string") {
      const max = LONG_TEXT_KEYS.has(key) ? MAX_LONG_TEXT_LENGTH : MAX_TEXT_LENGTH;
      if (v.length > max || cleanText(v) !== v) return { error: `${key} has text Whales can't use.` };
      clean[key] = v;
    } else {
      return { error: `${key} has a value a Whales config can't hold.` };
    }
  }
  return { name, settings: clean };
}

/** Control and format characters taken out, runs of white space made one space. */
function cleanText(text) {
  return text.replace(/[\p{Cc}\p{Cf}]/gu, "").replace(/\s+/g, " ");
}

/** A 429/503 reply when an upload of this size would go over a limit, else null. Counts stop at the limit (LIMIT),
 * so a check never reads more than a few dozen rows. */
async function rateLimit(env, uploader, now, day, size) {
  const c = await env.DB.prepare(
    `SELECT (SELECT COUNT(*) FROM (SELECT 1 FROM configs WHERE uploader = ?1 AND created > ?2 LIMIT ?4)) AS hour,
            (SELECT COUNT(*) FROM (SELECT 1 FROM configs WHERE uploader = ?1 AND created > ?3 LIMIT ?5)) AS day,
            COALESCE((SELECT uploads FROM upload_days WHERE day = ?6), 0) AS today,
            COALESCE((SELECT bytes FROM upload_days WHERE day = ?6), 0) AS todayBytes,
            COALESCE((SELECT SUM(bytes) FROM upload_days), 0) AS stored`)
    .bind(uploader, now - HOUR_MS, now - DAY_MS, PER_UPLOADER_PER_HOUR, PER_UPLOADER_PER_DAY, day).first();
  if (!c) return null;
  if (c.hour >= PER_UPLOADER_PER_HOUR)
    return reply(429, { error: "You've made a lot of codes. Try again in an hour." }, { "Retry-After": "3600" });
  if (c.day >= PER_UPLOADER_PER_DAY)
    return reply(429, { error: "You've made a lot of codes. Try again tomorrow." }, { "Retry-After": "86400" });
  if (c.today >= ALL_UPLOADS_PER_DAY || c.todayBytes + size > ALL_BYTES_PER_DAY)
    return reply(429, { error: "Whales' config storage has made all the codes it can today. Try again tomorrow." }, { "Retry-After": "3600" });
  if (c.stored + size > MAX_STORED_BYTES)
    return reply(503, { error: "Whales' config storage is full, so it can't make new codes. Codes made before still work." });
  return null;
}

async function uploaderKey(ip, salt) {
  const key = await crypto.subtle.importKey("raw", new TextEncoder().encode(salt), { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const mac = new Uint8Array(await crypto.subtle.sign("HMAC", key, new TextEncoder().encode(ip)));
  return [...mac.slice(0, 16)].map((b) => b.toString(16).padStart(2, "0")).join("");
}

/** 8 characters from the alphabet, evenly drawn (bytes past the last whole multiple of 30 are skipped). */
export function randomCode() {
  const limit = 256 - (256 % CODE_ALPHABET.length);
  let code = "";
  while (code.length < CODE_LENGTH) {
    for (const b of crypto.getRandomValues(new Uint8Array(16))) {
      if (b < limit && code.length < CODE_LENGTH) code += CODE_ALPHABET[b % CODE_ALPHABET.length];
    }
  }
  return code;
}

/** The body, or null as soon as it passes maxBytes (it isn't read further). */
async function readCapped(request, maxBytes) {
  if (!request.body) return new Uint8Array(0);
  const reader = request.body.getReader();
  const chunks = [];
  let total = 0;
  for (;;) {
    const { done, value } = await reader.read();
    if (done) break;
    total += value.byteLength;
    if (total > maxBytes) {
      await reader.cancel();
      return null;
    }
    chunks.push(value);
  }
  const all = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) { all.set(chunk, offset); offset += chunk.byteLength; }
  return all;
}

const tooBig = () => reply(413, { error: "That config is too big to share." });

function reply(status, body, headers = {}) {
  return new Response(JSON.stringify(body), {
    status,
    headers: {
      "Content-Type": "application/json; charset=utf-8",
      "Cache-Control": "no-store",
      "X-Content-Type-Options": "nosniff",
      ...headers,
    },
  });
}
