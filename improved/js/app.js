/*
 * Mouse Bridge uploader — minimal flow.
 *
 * Stages: connect → detect → flash → done.
 * One firmware ships compiled with the page and is loaded automatically.
 * The user can also Load a custom .hex from the Advanced drawer; after that
 * the primary action just flashes whatever is loaded.
 */

import { parseIntelHex } from './hex.js';
import { identifyUsb, lookupSignature, USB_FILTERS } from './boards.js';
import { AvrFlasher } from './avr.js';
import { Avr109Flasher } from './avr109.js';
import { sleep, touch1200 } from './serial.js';
import { generateSketch } from './sketch.js';

const $  = (sel) => document.querySelector(sel);
const $$ = (sel) => Array.from(document.querySelectorAll(sel));

const DEFAULT_FIRMWARE = { url: 'firmware/firmware.hex', name: 'firmware/firmware.hex' };

const state = {
  stage: 'connect',
  firmware: null,
  firmwareLabel: DEFAULT_FIRMWARE.name,
  port: null,
  portInfo: null,
  board: null,
  busy: false,
  flashDone: false,
  needsBootloader: false,
};

const serialSupported = typeof navigator !== 'undefined' && 'serial' in navigator;
const infoOf = (port) => identifyUsb(port.getInfo());
const sigText = (s) => s.map((b) => b.toString(16).padStart(2, '0')).join(' ');

/* ----------------------------------------------------------------- log */
const logEl = $('#log');
function log(msg, level = 'info') {
  const row = document.createElement('div');
  row.className = `log-row log-${level}`;
  const t = document.createElement('span'); t.className = 'log-time';
  t.textContent = new Date().toLocaleTimeString([], { hour12: false });
  const m = document.createElement('span'); m.className = 'log-msg';
  m.textContent = msg;
  row.append(t, m);
  logEl.append(row);
  logEl.scrollTop = logEl.scrollHeight;
}

/* ------------------------------------------------------------- theme */
const STORED_THEME = 'mb_theme';
function applyTheme(theme) {
  document.documentElement.setAttribute('data-theme', theme === 'light' ? 'light' : 'dark');
  try { localStorage.setItem(STORED_THEME, theme); } catch {}
}
applyTheme((() => { try { return localStorage.getItem(STORED_THEME); } catch { return null; } })() || 'dark');
$('#themeToggle').addEventListener('click', () => {
  const curr = document.documentElement.getAttribute('data-theme') || 'dark';
  applyTheme(curr === 'dark' ? 'light' : 'dark');
});

/* ---------------------------------------------------- firmware loader */
async function loadFirmware(source, label) {
  try {
    const text = typeof source === 'string' && source.startsWith(':')
      ? source
      : typeof source === 'string'
      ? await (await fetch(source, { cache: 'no-store' })).text()
      : source;
    const parsed = parseIntelHex(text);
    state.firmware = { ...parsed, name: label };
    state.firmwareLabel = label;
    $('#firmwareName').textContent = label;
    $('#firmwareSize').textContent = `${parsed.size.toLocaleString()} bytes · ${parsed.records} records`;
    log(`Loaded ${label}: ${parsed.size.toLocaleString()} bytes, ${parsed.records} records.`, 'ok');
    render();
  } catch (err) {
    state.firmware = null;
    $('#firmwareName').textContent = label + ' (not loaded)';
    $('#firmwareSize').textContent = '—';
    log(`Could not load ${label}: ${err.message}`, 'err');
    render();
  }
}
$('#customHex').addEventListener('change', async (e) => {
  const f = e.target.files && e.target.files[0];
  if (!f) return;
  await loadFirmware(await f.text(), f.name);
});

/* ---------------------------------------------- Raw-HID sketch generator */
const genInputs = ['optRawHid','optSerialCommands','optSerialDebug','optHoldMouseButtons','optForwardWheel','optVid','optPid'];
let lastSketchSource = '';

function readSketchOpts() {
  const q = (id, fallback) => $('#' + id) ? $('#' + id).value : fallback;
  const c = (id, fallback) => $('#' + id) ? $('#' + id).checked : fallback;
  return {
    rawhid:          true,                       // locked on in this UI
    serialCommands:  c('optSerialCommands', false),
    serialDebug:     c('optSerialDebug', false),
    passAllButtons:  c('optHoldMouseButtons', true),
    forwardWheel:    c('optForwardWheel', true),
    vid:             q('optVid', '0xCAFE'),
    pid:             q('optPid', '0x4002'),
    manufacturer:    'Generic Gaming Mouse',
    product:         'Mouse Bridge',
    version:         '2.0',
    clickHold:       15,
  };
}

function regenerateSketch() {
  if (!$('#sketchSource')) return;   // drawer not in DOM for some reason
  lastSketchSource = generateSketch(readSketchOpts());
  $('#sketchSource').textContent = lastSketchSource;
  const lines = lastSketchSource.split(/\n/).length;
  $('#sketchSize').textContent = `${lines} lines · ${lastSketchSource.length.toLocaleString()} chars`;
}

for (const id of genInputs) {
  const el = $('#' + id);
  if (!el) continue;
  el.addEventListener(el.type === 'checkbox' ? 'change' : 'input', regenerateSketch);
}

if ($('#copySketch')) {
  $('#copySketch').addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText(lastSketchSource || generateSketch(readSketchOpts()));
      log('Sketch copied — paste into Arduino IDE (File → New → Replace).', 'ok');
    } catch (err) {
      log(`Clipboard copy failed: ${err.message}. Select the preview text and copy manually.`, 'warn');
    }
  });
}

// Generate once up front and once again when the drawer first opens, in case a
// stale cached DOM delayed the inputs.
regenerateSketch();
if ($('#rawhidDrawer')) {
  $('#rawhidDrawer').addEventListener('toggle', () => { if ($('#rawhidDrawer').open) regenerateSketch(); });
}

/* ----------------------------------------------------------- stage */
const stageTitles = {
  connect: {
    eyebrow: 'STEP 1 — CONNECT',
    title: 'Plug the Leonardo in',
    sub: 'Use a data-capable USB cable, then grant the browser access to the board’s COM port.',
  },
  detect: {
    eyebrow: 'STEP 2 — DETECT',
    title: 'Verify the board',
    sub: 'The page reads the USB descriptor (or wakes the bootloader) to confirm the chip is a 32U4.',
  },
  flash: {
    eyebrow: 'STEP 3 — FLASH',
    title: 'Write the firmware',
    sub: 'A 1200-baud touch drops the board into Caterina; the page streams the .hex one 128-byte page at a time.',
  },
  done: {
    eyebrow: 'STEP 4 — DONE',
    title: 'Flashed!',
    sub: 'Unplug the Leonardo, plug it into the gaming PC. The checklist below walks you through the rest.',
  },
};
function setStage(next) { state.stage = next; document.body.dataset.step = next; render(); }
function setPill(stateName, text) { const p = $('#stagePill'); p.dataset.state = stateName; p.textContent = text; }
function setProgress(done, total) {
  const bar = $('#progressBar'), pct = $('#progressPct'), wrap = $('#progress');
  wrap.hidden = false;
  const percent = total ? Math.min(100, Math.round((done / total) * 100)) : 0;
  bar.style.width = `${percent}%`;
  pct.textContent = `${percent}%`;
}
function hideProgress() { $('#progress').hidden = true; }
function setBusy(busy) { state.busy = busy; render(); }

/* ------------------------------------------------------------- ports */
async function refreshPorts() {
  if (!serialSupported) return;
  const list = $('#portList');
  list.textContent = '';
  let ports = [];
  try { ports = await navigator.serial.getPorts(); } catch {}
  if (!ports.length) {
    const empty = document.createElement('li');
    empty.className = 'empty';
    empty.textContent = 'No ports authorised yet — plug the board in and click "Show COM ports".';
    list.append(empty);
    return;
  }
  for (const port of ports) {
    const info = infoOf(port);
    const li = document.createElement('li');
    li.className = 'port' + (state.port === port ? ' active' : '');
    const main = document.createElement('div'); main.className = 'port-main';
    const title = document.createElement('strong'); title.textContent = info.label;
    const note = document.createElement('span'); note.className = 'port-note';
    note.textContent = `${info.ids}${info.bridge ? ' · ' + info.bridge : ''}`;
    main.append(title, note);
    const btn = document.createElement('button');
    btn.type = 'button'; btn.className = 'pill';
    btn.textContent = state.port === port ? 'selected' : 'select';
    btn.addEventListener('click', () => selectPort(port));
    li.append(main, btn);
    list.append(li);
  }
}
async function selectPort(port) {
  if (state.busy) return;
  state.port = port;
  state.portInfo = infoOf(port);
  state.board = null;
  state.needsBootloader = false;
  log(`Selected ${state.portInfo.label} (${state.portInfo.ids}).`);
  await refreshPorts();
  setStage('detect');
  await detectBoard();
}
async function requestPort() {
  if (!serialSupported) return;
  try {
    const port = await navigator.serial.requestPort({ filters: USB_FILTERS });
    await selectPort(port);
  } catch (err) {
    if (err && err.name === 'NotFoundError') { log('No port was chosen.', 'muted'); return; }
    log(`Could not get access to the port: ${err.message}`, 'err');
  }
}

/* ------------------------------------------------------------- detect */
async function detectBoard() {
  if (!serialSupported || !state.port || state.busy) return;
  const usb = state.portInfo || infoOf(state.port);
  if (usb.protocol === 'avr109' && !usb.bootloader) {
    const chip = usb.chipSignature ? lookupSignature(usb.chipSignature) : null;
    state.board = { chip, via: 'usb', signature: usb.chipSignature || null };
    log(`Detected ${usb.label} from its USB IDs (${usb.bridge}).`, 'ok');
    render();
    return;
  }
  setBusy(true);
  setPill('busy', 'detecting…');
  try {
    if (usb.protocol === 'avr109') {
      const flasher = new Avr109Flasher({ log });
      try {
        await flasher.open(state.port);
        const info = await flasher.identify();
        const chip = info.signature ? lookupSignature(info.signature) : null;
        state.board = { chip, via: 'bootloader', signature: info.signature, pageSize: info.pageSize, version: info.version };
        log(`Caterina ${info.version || '?'} answered · ${info.pageSize || '?'}-byte pages.`, 'ok');
        if (chip) log(`Signature ${sigText(info.signature)} → ${chip.name}.`, chip.supported ? 'ok' : 'warn');
      } finally { await flasher.close(); }
    } else {
      const flasher = new AvrFlasher({ log });
      try {
        log('Resetting the board so its bootloader answers…');
        const baud = await flasher.connect(state.port);
        log(`Bootloader answered at ${baud} baud.`, 'ok');
        const signature = await flasher.readSignature();
        const chip = lookupSignature(signature);
        state.board = { chip, via: 'stk500', signature, baud };
        log(`Signature ${sigText(signature)} → ${chip.name}.`, chip.supported ? 'ok' : 'warn');
      } finally { await flasher.close(); }
    }
  } catch (err) {
    state.board = { error: err.message };
    log(`Board detection failed: ${err.message}`, 'err');
  } finally {
    setBusy(false);
    render();
  }
}

if (serialSupported) {
  navigator.serial.addEventListener('connect', () => { log('A serial device was plugged in.'); refreshPorts(); });
  navigator.serial.addEventListener('disconnect', () => { log('A serial device was unplugged.', 'warn'); state.board = null; refreshPorts(); render(); });
}

/* ------------------------------------------------------------- flash */
async function startUpload() {
  if (state.busy) return;
  if (!state.firmware) { log('Firmware did not load — reload the page.', 'err'); return; }
  if (!state.port)     { log('Connect the board first.', 'warn'); return; }
  const usb = state.portInfo || infoOf(state.port);
  if (usb.supported === false) { log(usb.reason || 'This board cannot be flashed from the browser.', 'err'); return; }

  state.flashDone = false;
  state.needsBootloader = false;
  setStage('flash');
  setBusy(true);
  setPill('busy', 'flashing…');
  setProgress(0, 1);

  try {
    if (usb.protocol === 'avr109') await uploadAvr109();
    else await uploadStk500();
  } catch (err) {
    if (err && err.code === 'BOOTLOADER_PORT_NEEDED') {
      state.needsBootloader = true;
      log(err.message, 'warn');
      setPill('warn', 'select bootloader port');
    } else {
      log(`Upload failed: ${err.message}`, 'err');
      setPill('error', 'failed');
      hideProgress();
    }
  } finally {
    setBusy(false);
    render();
  }
}

async function uploadStk500() {
  const flasher = new AvrFlasher({ log, onProgress: setProgress });
  try {
    log(`Uploading ${state.firmware.name} (${state.firmware.size.toLocaleString()} bytes)…`);
    await flasher.connect(state.port);
    const signature = await flasher.readSignature();
    const chip = lookupSignature(signature);
    if (!chip.supported) throw new Error(chip.reason || `${chip.name} is not supported.`);
    state.board = { chip, via: 'stk500', signature, baud: flasher.baud };
    render();
    const result = await flasher.upload(state.firmware, chip);
    log(`Done — ${result.bytes.toLocaleString()} bytes written in ${result.pages} pages.`, 'ok');
    state.flashDone = true;
    setPill('ok', 'flashed');
    setTimeout(hideProgress, 1200);
    setStage('done');
  } finally { await flasher.close(); }
}

async function uploadAvr109() {
  const usb = state.portInfo || infoOf(state.port);
  let target = usb.bootloader ? state.port : await findBootloaderPort();
  if (!target) {
    log('Sending the 1200-baud touch so the board restarts into its bootloader…');
    await touch1200(state.port, log);
    log('Waiting for the bootloader port to appear…');
    target = await findBootloaderPort(3000);
  }
  if (!target) {
    try { target = await navigator.serial.requestPort(); } catch { target = null; }
  }
  if (!target) {
    const err = new Error('The board is in its bootloader (~8 seconds). Click "Select bootloader port" to finish.');
    err.code = 'BOOTLOADER_PORT_NEEDED';
    throw err;
  }
  await runAvr109Upload(target);
}

async function findBootloaderPort(waitMs = 0) {
  const deadline = Date.now() + waitMs;
  do {
    let ports = [];
    try { ports = await navigator.serial.getPorts(); } catch {}
    const found = ports.find((p) => infoOf(p).bootloader);
    if (found) return found;
    if (waitMs > 0) await sleep(250);
  } while (Date.now() < deadline);
  return null;
}

async function runAvr109Upload(port) {
  const flasher = new Avr109Flasher({ log, onProgress: setProgress });
  try {
    log(`Uploading ${state.firmware.name} (${state.firmware.size.toLocaleString()} bytes)…`);
    await flasher.open(port);
    const info = await flasher.identify();
    const chip = (info.signature ? lookupSignature(info.signature) : null)
      || (state.portInfo && state.portInfo.chipSignature ? lookupSignature(state.portInfo.chipSignature) : null);
    if (!chip) throw new Error('Could not identify the chip behind this port.');
    if (!chip.supported) throw new Error(chip.reason || `${chip.name} is not supported.`);
    state.port = port;
    state.portInfo = infoOf(port);
    state.board = { chip, via: 'bootloader', signature: info.signature, pageSize: info.pageSize, version: info.version };
    render();
    const result = await flasher.upload(state.firmware, { pageSize: info.pageSize || 128, maxApp: chip.flash });
    log(`Done — ${result.bytes.toLocaleString()} bytes written in ${result.pages} pages.`, 'ok');
    state.flashDone = true;
    setPill('ok', 'flashed');
    setTimeout(hideProgress, 1200);
    setStage('done');
    reacquireSketchPort();
  } finally { await flasher.close(); }
}

async function reacquireSketchPort() {
  const deadline = Date.now() + 9000;
  while (Date.now() < deadline) {
    let ports = [];
    try { ports = await navigator.serial.getPorts(); } catch {}
    const sketch = ports.find((p) => { const i = infoOf(p); return i.protocol === 'avr109' && !i.bootloader; });
    if (sketch) {
      state.port = sketch;
      state.portInfo = infoOf(sketch);
      log('Board is back in sketch mode — its port is selected again.', 'ok');
      await refreshPorts(); render(); return;
    }
    await sleep(400);
  }
}

/* ---------------------------------------------------- primary button */
function primaryActionForStage() {
  const hasFirmware = Boolean(state.firmware);
  const hasPort = Boolean(state.port);
  const supported = state.board && state.board.chip && state.board.chip.supported;
  if (state.busy) return { label: 'Working…', disabled: true, run: () => {} };

  switch (state.stage) {
    case 'connect':
      return { label: 'Show COM ports', run: requestPort };
    case 'detect':
      if (!hasPort) return { label: 'Show COM ports', run: requestPort };
      if (state.needsBootloader) return { label: 'Select bootloader port', run: requestPort };
      if (!state.board) return { label: 'Detect board', run: detectBoard };
      if (supported) return {
        label: hasFirmware ? 'Flash firmware' : 'Firmware did not load',
        run: startUpload,
        disabled: !hasFirmware,
      };
      return { label: 'Try another port', run: requestPort };
    case 'flash':
      if (state.needsBootloader) return { label: 'Select bootloader port', run: requestPort };
      if (state.flashDone) return { label: 'Flash another board', run: () => { state.flashDone = false; setStage('connect'); } };
      return { label: 'Flash firmware', run: startUpload };
    case 'done':
      return { label: 'Flash another board', run: () => { state.flashDone = false; setStage('connect'); } };
  }
  return { label: 'Continue', run: () => {} };
}

/* ---------------------------------------------------------- render */
function render() {
  const t = stageTitles[state.stage];
  $('#stageEyebrow').textContent = t.eyebrow;
  $('#stageTitle').textContent   = t.title;
  $('#stageSub').textContent     = t.sub;

  if (!state.busy) {
    if (state.stage === 'connect')   setPill('idle', state.port ? 'port ready' : 'waiting');
    else if (state.stage === 'detect') {
      if (state.board && state.board.chip && state.board.chip.supported) setPill('ok', 'board ready');
      else if (state.board && state.board.error) setPill('error', 'not detected');
      else setPill('idle', 'detecting');
    } else if (state.stage === 'flash') {
      if (state.flashDone) setPill('ok', 'flashed');
    } else if (state.stage === 'done') {
      setPill('ok', 'flashed');
    }
  }

  const order = ['connect', 'detect', 'flash', 'done'];
  const idx = order.indexOf(state.stage);
  $$('.rail li').forEach((li, i) => {
    li.classList.toggle('done', i < idx || (state.flashDone && i === idx));
    li.classList.toggle('active', i === idx);
  });

  const usb = state.port ? state.portInfo || infoOf(state.port) : null;
  const chip = state.board && state.board.chip;
  $('#boardFacts').hidden = !(usb || chip);
  if (usb) {
    $('#factPort').textContent = usb.label;
    $('#factUsb').textContent = `${usb.bridge} (${usb.ids})`;
  }
  $('#factChip').textContent = chip
    ? `${chip.name}${chip.note ? ' — ' + chip.note : ''}`
    : state.board && state.board.error ? 'not detected' : '—';
  const board = state.board || {};
  $('#factBaud').textContent = board.via === 'stk500' ? `${board.baud} baud`
    : board.via === 'bootloader' ? `Caterina ${board.version || '?'}`
    : board.via === 'usb' ? 'USB IDs (sketch mode)' : '—';

  const items = [
    ['Firmware loaded',    Boolean(state.firmware)],
    ['Board on a COM port', Boolean(state.port)],
    ['Chip supported',     Boolean(chip && chip.supported)],
  ];
  const r = $('#readiness');
  r.textContent = '';
  for (const [label, met] of items) {
    const li = document.createElement('li');
    li.textContent = label;
    li.classList.toggle('met', Boolean(met));
    r.append(li);
  }
  r.hidden = state.stage === 'done';

  $('#doneCard').hidden = state.stage !== 'done';

  const action = primaryActionForStage();
  const btn = $('#primaryBtn');
  btn.textContent = action.label;
  btn.disabled = Boolean(action.disabled) || state.busy || !serialSupported;
  btn.onclick = () => action.run();

  const secondary = $('#secondaryBtn');
  if (state.stage !== 'connect' && !state.busy && state.stage !== 'done') {
    secondary.hidden = false;
    secondary.textContent = 'Pick a different port';
    secondary.onclick = () => requestPort();
  } else {
    secondary.hidden = true;
  }

  const tertiary = $('#tertiaryBtn');
  if (state.stage === 'detect' && state.port && !state.busy) {
    tertiary.hidden = false;
    tertiary.textContent = 'Detect again';
    tertiary.onclick = () => detectBoard();
  } else {
    tertiary.hidden = true;
  }
}

/* ------------------------------------------------- browser support */
if (!serialSupported) {
  const badge = $('#supportBadge'); badge.dataset.state = 'bad'; badge.textContent = 'no web serial';
  $('#unsupportedBanner').classList.remove('hidden');
  $('#unsupportedReason').textContent = window.isSecureContext
    ? 'This page cannot reach the serial API — it may be embedded in a preview panel. Open it in its own tab, or use Chrome / Edge on desktop.'
    : `Web Serial needs a secure origin. Load this page over HTTPS or on http://localhost. This page is on ${window.location.origin}.`;
  log('Web Serial is unavailable, so no port can be opened from this page.', 'err');
} else {
  const badge = $('#supportBadge'); badge.dataset.state = 'ok'; badge.textContent = 'web serial ready';
  log('Web Serial is available. Plug in the Leonardo and grant access to its port.');
}
$('#openTab').addEventListener('click', () => window.open(window.location.href, '_blank', 'noopener'));
$('#clearLog').addEventListener('click', () => { logEl.textContent = ''; });

document.addEventListener('keydown', (e) => {
  if (e.target.tagName === 'INPUT' || e.target.tagName === 'TEXTAREA') return;
  if (e.key === 'Enter' && !$('#primaryBtn').disabled) {
    e.preventDefault();
    $('#primaryBtn').click();
  }
});

/* ------------------------------------------------- boot */
loadFirmware(DEFAULT_FIRMWARE.url, DEFAULT_FIRMWARE.name);
refreshPorts();
render();
