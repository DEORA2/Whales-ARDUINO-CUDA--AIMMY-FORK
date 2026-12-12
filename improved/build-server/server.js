#!/usr/bin/env node
/*
 * mouse_bridge build server.
 *
 * Tiny HTTP wrapper around `arduino-cli compile`. The uploader page POSTs a
 * sketch to /compile and gets back the Intel-HEX payload ready to flash.
 * The page then flashes it over Web Serial using the 1200-baud touch — the
 * build server never talks to the Arduino itself. Keep it local.
 *
 * Dependencies: Node 18+ (for built-in fetch and child_process.spawn), and
 * arduino-cli on PATH. On first run the server installs the Arduino AVR
 * core (arduino:avr) and the two libraries the sketch needs:
 *   - USB Host Shield Library 2.0
 *   - HID-Project (NicoHood)
 *
 * Run it:
 *   cd build-server
 *   node server.js            # default port 8787
 *   PORT=9000 node server.js  # or pick your own
 *
 * Endpoints:
 *   GET  /health     -> { ok, cliVersion, core }
 *   POST /compile    body { source, fqbn?, filename? } -> { hex, elapsedMs }
 *   OPTIONS *        CORS preflight (allow-all; kept local anyway)
 *
 * This server never writes outside its own temp dir, never runs the compiled
 * binary, and never talks to any USB device. The "untrusted data" risk is
 * only: a hostile page on the same machine posts a bad sketch. arduino-cli
 * compiles it in a scratch directory and returns the .hex (or the error).
 */

import http from 'node:http';
import { spawn } from 'node:child_process';
import { mkdtemp, writeFile, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';

const PORT = Number(process.env.PORT || 8787);
const FQBN = process.env.FQBN || 'arduino:avr:leonardo';
const CLI  = process.env.ARDUINO_CLI || 'arduino-cli';
const REQUIRED_LIBS = [
  'USB Host Shield Library 2.0',
  'HID-Project',
];

function run(cmd, args, { input } = {}) {
  return new Promise((resolve, reject) => {
    const p = spawn(cmd, args, { stdio: ['pipe', 'pipe', 'pipe'], shell: false });
    let out = '', err = '';
    p.stdout.on('data', (b) => (out += b.toString()));
    p.stderr.on('data', (b) => (err += b.toString()));
    p.on('error', reject);
    p.on('close', (code) => {
      if (code === 0) resolve({ out, err });
      else reject(Object.assign(new Error(err.trim() || `exit ${code}`), { out, err, code }));
    });
    if (input != null) { p.stdin.write(input); p.stdin.end(); }
  });
}

async function cliVersion() {
  try {
    const { out } = await run(CLI, ['version', '--format', 'json']);
    const parsed = JSON.parse(out);
    return parsed.VersionString || parsed.version || out.trim();
  } catch (e) {
    throw new Error(
      `arduino-cli is not on PATH (looked for "${CLI}"). Install it from ` +
      'https://arduino.github.io/arduino-cli/latest/installation/ and try again.',
    );
  }
}

async function ensureCore() {
  // Fast path: core already installed?
  try {
    const { out } = await run(CLI, ['core', 'list', '--format', 'json']);
    const cores = JSON.parse(out);
    const platforms = Array.isArray(cores) ? cores : (cores.platforms || []);
    if (platforms.some((p) => (p.id || p.ID || '').startsWith('arduino:avr'))) return 'arduino:avr';
  } catch { /* fall through to install */ }
  console.log('[build-server] installing arduino:avr core (first-run)…');
  await run(CLI, ['core', 'update-index']);
  await run(CLI, ['core', 'install', 'arduino:avr']);
  return 'arduino:avr';
}

async function ensureLibs() {
  try {
    const { out } = await run(CLI, ['lib', 'list', '--format', 'json']);
    const parsed = JSON.parse(out);
    const installed = (parsed.installed_libraries || parsed || []).map((l) => (l.library && l.library.name) || l.Name || '').filter(Boolean);
    const missing = REQUIRED_LIBS.filter((name) => !installed.some((i) => i.toLowerCase() === name.toLowerCase()));
    if (!missing.length) return;
    for (const name of missing) {
      console.log(`[build-server] installing library "${name}"…`);
      await run(CLI, ['lib', 'install', name]);
    }
  } catch (err) {
    console.warn('[build-server] library check/install failed — compile may still succeed if they are present:', err.message);
  }
}

async function compileSketch({ source, fqbn, filename }) {
  const effFqbn = fqbn || FQBN;
  const name = (filename || 'mouse_bridge.ino').replace(/[^A-Za-z0-9_.-]/g, '_');
  const base = name.replace(/\.ino$/i, '');
  const dir = await mkdtemp(path.join(tmpdir(), 'mbbuild-'));
  const sketchDir = path.join(dir, base);
  await mkdtemp(sketchDir).catch(async () => { await (await import('node:fs/promises')).mkdir(sketchDir, { recursive: true }); });
  const sketchPath = path.join(sketchDir, `${base}.ino`);
  await writeFile(sketchPath, source);

  const outDir = path.join(dir, 'out');
  const t0 = Date.now();
  try {
    await run(CLI, ['compile', '--fqbn', effFqbn, '--output-dir', outDir, sketchPath]);
    // arduino-cli writes <name>.ino.hex by default
    const hexPath = path.join(outDir, `${base}.ino.hex`);
    const hex = await readFile(hexPath, 'utf8');
    return { hex, elapsedMs: Date.now() - t0 };
  } finally {
    rm(dir, { recursive: true, force: true }).catch(() => {});
  }
}

/* ---------------------------------------------------------- http glue */

function cors(res) {
  res.setHeader('Access-Control-Allow-Origin', '*');
  res.setHeader('Access-Control-Allow-Methods', 'GET,POST,OPTIONS');
  res.setHeader('Access-Control-Allow-Headers', 'Content-Type');
}

function json(res, code, body) {
  cors(res);
  res.statusCode = code;
  res.setHeader('Content-Type', 'application/json');
  res.end(JSON.stringify(body));
}

async function readJson(req) {
  const chunks = [];
  for await (const c of req) {
    chunks.push(c);
    if (Buffer.concat(chunks).length > 2 * 1024 * 1024) throw new Error('payload > 2 MiB');
  }
  return JSON.parse(Buffer.concat(chunks).toString('utf8') || '{}');
}

const server = http.createServer(async (req, res) => {
  if (req.method === 'OPTIONS') { cors(res); res.statusCode = 204; return res.end(); }

  if (req.method === 'GET' && req.url === '/health') {
    try {
      const v = await cliVersion();
      return json(res, 200, { ok: true, cliVersion: v, core: 'arduino:avr' });
    } catch (err) { return json(res, 500, { ok: false, error: err.message }); }
  }

  if (req.method === 'POST' && req.url === '/compile') {
    try {
      const body = await readJson(req);
      if (!body.source) return json(res, 400, { error: 'body.source is required' });
      const result = await compileSketch(body);
      return json(res, 200, result);
    } catch (err) {
      return json(res, 500, { error: err.message, stderr: err.err });
    }
  }

  cors(res);
  res.statusCode = 404;
  res.end(JSON.stringify({ error: 'not found' }));
});

(async () => {
  try {
    const v = await cliVersion();
    console.log(`[build-server] arduino-cli: ${v}`);
    await ensureCore();
    await ensureLibs();
  } catch (err) {
    console.error('[build-server] startup check failed:', err.message);
    console.error('[build-server] serving anyway — /compile will report the same error.');
  }
  server.listen(PORT, '127.0.0.1', () => {
    console.log(`[build-server] listening on http://localhost:${PORT}`);
    console.log('[build-server] point the uploader\'s "Build server" field here and click Build & Flash.');
  });
})();
