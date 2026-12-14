-- Whales config share codes (Cloudflare D1). Safe to run again: it only creates what's missing.

CREATE TABLE IF NOT EXISTS configs (
  code     TEXT PRIMARY KEY,   -- 8 characters, shown as ABCD-EFGH
  name     TEXT NOT NULL,      -- the config's name, as the uploader called it
  settings TEXT NOT NULL,      -- the config's settings as a JSON object
  created  INTEGER NOT NULL,   -- Unix time in milliseconds
  uploader TEXT NOT NULL       -- keyed hash of the uploader's IP, only for the upload limits
);

-- Counting one uploader's recent codes reads only their rows
CREATE INDEX IF NOT EXISTS configs_by_uploader ON configs (uploader, created);

-- Codes made and bytes stored per UTC day, for the daily limits and the cap on everything stored
CREATE TABLE IF NOT EXISTS upload_days (
  day     TEXT PRIMARY KEY,    -- YYYY-MM-DD
  uploads INTEGER NOT NULL,
  bytes   INTEGER NOT NULL DEFAULT 0
);
