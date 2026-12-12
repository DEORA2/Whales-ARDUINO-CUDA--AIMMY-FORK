import { parseIntelHex } from './hex.js';
import { identifyUsb, lookupSignature, USB_FILTERS } from './boards.js';
import { AvrFlasher } from './avr.js';
import { Avr109Flasher } from './avr109.js';
import { sleep, touch1200 } from './serial.js';

const $ = (selector) => document.querySelector(selector);

const SERVED_FIRMWARE = 'firmware/firmware.hex';

const state = {
  firmware: null,
  port: null,
  portInfo: null,
  board: null,
  busy: false,
  needsBootloader: false,
  flashComplete: false,
};

const serialSupported = typeof navigator !== 'undefined' && 'serial' in navigator;

const infoOf = (port) => identifyUsb(port.getInfo());
const sigText = (signature) => signature.map((b) => b.toString(16).padStart(2, '0')).join(' ');

/* ------------------------------------------------------------------ log */

const logEl = $('#log');

function log(message, level = 'info') {
  const row = document.createElement('div');
  row.className = `log-row log-${level}`;
  const time = document.createElement('span');
  time.className = 'log-time';
  time.textContent = new Date().toLocaleTimeString([], { hour12: false });
  const text = document.createElement('span');
  text.className = 'log-msg';
  text.textContent = message;
  row.append(time, text);
  logEl.append(row);
  logEl.scrollTop = logEl.scrollHeight;
}

/* ------------------------------------------------------------- firmware */

function setFirmware(hex, name) {
  state.firmware = { ...hex, name };
  log(`Loaded ${name}: ${hex.size.toLocaleString()} bytes, ${hex.records} records.`, 'ok');
  render();
}

(async function loadServedFirmware() {
  try {
    const response = await fetch(SERVED_FIRMWARE, { cache: 'no-store' });
    if (!response.ok) throw new Error(`HTTP ${response.status}`);
    setFirmware(parseIntelHex(await response.text()), SERVED_FIRMWARE);
  } catch (err) {
    state.firmware = null;
    log(`Could not load ${SERVED_FIRMWARE} (${err.message}). Reload the page to try again.`, 'err');
  }
})();

/* ----------------------------------------------------------------- port */

async function refreshPorts() {
  if (!serialSupported) return;
  const list = $('#portList');
  list.textContent = '';

  let ports = [];
  try {
    ports = await navigator.serial.getPorts();
  } catch {
    ports = [];
  }

  if (!ports.length) {
    const empty = document.createElement('li');
    empty.className = 'empty';
    empty.textContent = 'No port access yet — plug the board in and click “Show COM Ports”.';
    list.append(empty);
  }

  for (const port of ports) {
    const info = infoOf(port);
    const item = document.createElement('li');
    item.className = 'port' + (state.port === port ? ' active' : '');

    const main = document.createElement('div');
    main.className = 'port-main';
    const title = document.createElement('strong');
    title.textContent = info.label;
    const note = document.createElement('span');
    note.className = 'port-note';
    note.textContent = `${info.ids}${info.bridge ? ' · ' + info.bridge : ''}`;
    main.append(title, note);

    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'pill';
    button.textContent = state.port === port ? 'selected' : 'select';
    button.addEventListener('click', () => selectPort(port));

    item.append(main, button);
    list.append(item);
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
  render();
  await detectBoard();
}

async function requestPort(useFilters) {
  if (!serialSupported) return;
  try {
    const port = await navigator.serial.requestPort(useFilters ? { filters: USB_FILTERS } : {});
    await selectPort(port);
  } catch (err) {
    if (err && err.name === 'NotFoundError') {
      log('No port was chosen.', 'muted');
      return;
    }
    log(`Could not get access to the port: ${err.message}`, 'err');
  }
}

$('#connectAllBtn').addEventListener('click', () => requestPort(false));
$('#detectBtn').addEventListener('click', () => detectBoard());

/* ------------------------------------------------------------- detection */

async function detectBoard() {
  if (!serialSupported) return;
  if (!state.port) {
    log('Pick a COM port first.', 'warn');
    return;
  }
  if (state.busy) return;

  const usb = state.portInfo || infoOf(state.port);

  // Leonardo/Micro while the sketch runs: identify from the USB descriptor only.
  // Restarting it into the bootloader here would need a fresh port permission.
  if (usb.protocol === 'avr109' && !usb.bootloader) {
    const chip = usb.chipSignature ? lookupSignature(usb.chipSignature) : null;
    state.board = { chip, via: 'usb', signature: usb.chipSignature || null, baud: null };
    log(`Detected ${usb.label} from its USB IDs (${usb.bridge}).`, 'ok');
    if (chip) {
      log(`${chip.name} — the signature itself is read from the bootloader during the upload.`);
    }
    render();
    return;
  }

  setBusy(true);
  try {
    if (usb.protocol === 'avr109') {
      const flasher = new Avr109Flasher({ log });
      try {
        await flasher.open(state.port);
        const info = await flasher.identify();
        const chip = info.signature ? lookupSignature(info.signature) : null;
        state.board = {
          chip,
          via: 'bootloader',
          signature: info.signature,
          pageSize: info.pageSize,
          version: info.version,
          baud: null,
        };
        log(`Caterina ${info.version || '?'} answered · ${info.pageSize || '?'}-byte pages.`, 'ok');
        if (chip) {
          log(`Signature ${sigText(info.signature)} → ${chip.name}.`, chip.supported ? 'ok' : 'warn');
          if (!chip.supported) log(chip.reason, 'warn');
        }
      } finally {
        await flasher.close();
      }
    } else {
      const flasher = new AvrFlasher({ log });
      try {
        log('Resetting the board so its bootloader answers…');
        const baud = await flasher.connect(state.port);
        log(`Bootloader answered at ${baud} baud.`, 'ok');
        const signature = await flasher.readSignature();
        const chip = lookupSignature(signature);
        state.board = { chip, via: 'stk500', signature, baud };
        log(`Signature ${sigText(signature)} → ${chip.name}${chip.note ? ' (' + chip.note + ')' : ''}.`, chip.supported ? 'ok' : 'warn');
        if (!chip.supported) log(chip.reason, 'warn');
      } finally {
        await flasher.close();
      }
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
  navigator.serial.addEventListener('connect', () => {
    log('A serial device was plugged in.');
    refreshPorts();
  });
  navigator.serial.addEventListener('disconnect', () => {
    log('A serial device was unplugged.', 'warn');
    state.board = null;
    refreshPorts();
    render();
  });
}

/* ---------------------------------------------------------------- upload */

async function startUpload() {
  if (state.busy) return;
  if (!state.firmware) {
    log('The firmware has not loaded yet — reload the page.', 'warn');
    return;
  }
  if (!state.port) {
    log('Connect the board first.', 'warn');
    return;
  }

  const usb = state.portInfo || infoOf(state.port);
  if (usb.supported === false) {
    log(usb.reason || 'This board cannot be flashed from the browser.', 'err');
    return;
  }

  state.flashComplete = false;
  setBusy(true);
  setProgress(0, 1);
  state.needsBootloader = false;

  try {
    if (usb.protocol === 'avr109') {
      await uploadAvr109();
    } else {
      await uploadStk500();
    }
  } catch (err) {
    if (err && err.code === 'BOOTLOADER_PORT_NEEDED') {
      state.needsBootloader = true;
      log(err.message, 'warn');
    } else {
      log(`Upload failed: ${err.message}`, 'err');
      $('#progress').hidden = true;
    }
  } finally {
    setBusy(false);
    render();
  }
}

$('#uploadBtn').addEventListener('click', startUpload);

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
    log(
      `Done — ${result.bytes.toLocaleString()} bytes written to ${chip.name} in ${result.pages} pages. ` +
        'The board restarts on its own.',
      'ok',
    );
    setTimeout(() => {
      $('#progress').hidden = true;
    }, 1200);
  } finally {
    await flasher.close();
  }
}

/* Leonardo / Micro: AVR109 over the Caterina bootloader. */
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
    // The click's user activation may still be valid, in which case the picker
    // opens by itself; if not, the UI offers a button instead.
    try {
      target = await navigator.serial.requestPort();
    } catch {
      target = null;
    }
  }

  if (!target) {
    const err = new Error(
      'The board is waiting in its bootloader (about 8 seconds). Select its new port to finish the upload.',
    );
    err.code = 'BOOTLOADER_PORT_NEEDED';
    throw err;
  }

  await runAvr109Upload(target);
}

/** Look for an already-authorised Caterina port, optionally polling for one. */
async function findBootloaderPort(waitMs = 0) {
  const deadline = Date.now() + waitMs;
  do {
    let ports = [];
    try {
      ports = await navigator.serial.getPorts();
    } catch {
      ports = [];
    }
    const found = ports.find((candidate) => infoOf(candidate).bootloader);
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
    const chip =
      (info.signature ? lookupSignature(info.signature) : null) ||
      (state.portInfo && state.portInfo.chipSignature
        ? lookupSignature(state.portInfo.chipSignature)
        : null);
    if (!chip) throw new Error('Could not identify the chip behind this port.');
    if (!chip.supported) throw new Error(chip.reason || `${chip.name} is not supported.`);

    log(`Caterina ${info.version || '?'} · ${chip.name} · ${info.pageSize || 128}-byte pages.`, 'ok');
    state.port = port;
    state.portInfo = infoOf(port);
    state.board = {
      chip,
      via: 'bootloader',
      signature: info.signature,
      pageSize: info.pageSize,
      version: info.version,
      baud: null,
    };
    render();

    const result = await flasher.upload(state.firmware, {
      pageSize: info.pageSize || 128,
      maxApp: chip.flash,
    });
    log(
      `Done — ${result.bytes.toLocaleString()} bytes written to ${chip.name} in ${result.pages} pages. ` +
        'The board leaves its bootloader and starts the new sketch within a few seconds.',
      'ok',
    );
    state.flashComplete = true;
    log('You have successfully formatted your Arduino Leonardo R3', 'ok');
    setTimeout(() => {
      $('#progress').hidden = true;
    }, 1200);
    reacquireSketchPort();
  } finally {
    await flasher.close();
  }
}

$('#bootloaderBtn').addEventListener('click', async () => {
  if (state.busy) return;
  let port = null;
  try {
    port = await navigator.serial.requestPort();
  } catch (err) {
    if (err && err.name === 'NotFoundError') return;
    log(`Could not get access to the port: ${err.message}`, 'err');
    return;
  }

  state.needsBootloader = false;
  state.flashComplete = false;
  setBusy(true);
  setProgress(0, 1);
  try {
    await runAvr109Upload(port);
  } catch (err) {
    log(`Upload failed: ${err.message}`, 'err');
    $('#progress').hidden = true;
  } finally {
    setBusy(false);
    await refreshPorts();
    render();
  }
});

/** After flashing, the board comes back as the sketch port — pick it up again. */
async function reacquireSketchPort() {
  const deadline = Date.now() + 9000;
  while (Date.now() < deadline) {
    let ports = [];
    try {
      ports = await navigator.serial.getPorts();
    } catch {
      ports = [];
    }
    const sketch = ports.find((candidate) => {
      const info = infoOf(candidate);
      return info.protocol === 'avr109' && !info.bootloader;
    });
    if (sketch) {
      state.port = sketch;
      state.portInfo = infoOf(sketch);
      log('Board is back in sketch mode — its port is selected again.', 'ok');
      await refreshPorts();
      render();
      return;
    }
    await sleep(400);
  }
  log('Completed', 'ok');
}

function setProgress(done, total) {
  const bar = $('#progressBar');
  const wrap = $('#progress');
  wrap.hidden = false;
  const percent = total ? Math.min(100, Math.round((done / total) * 100)) : 0;
  bar.style.width = `${percent}%`;
  bar.title = `${percent}%`;
}

/* --------------------------------------------------------------- render */

function setBusy(busy) {
  state.busy = busy;
  for (const id of ['#connectAllBtn', '#detectBtn']) {
    $(id).disabled = busy || !serialSupported;
  }
  $('#uploadBtn').textContent = busy ? 'Working…' : 'Upload';
  render();
}

function render() {
  const hasFirmware = Boolean(state.firmware);

  // step 4 — board
  const usb = state.port ? state.portInfo || infoOf(state.port) : null;
  const chip = state.board && state.board.chip;
  const detected = Boolean(chip);
  const boardCard = document.querySelector('[data-step="board"]');
  boardCard.classList.toggle('done', detected);
  $('#boardTag').dataset.state = detected ? (chip.supported ? 'ok' : 'warn') : '';
  $('#boardTag').textContent = detected
    ? chip.supported
      ? 'ready'
      : 'unsupported'
    : state.port
      ? 'port selected'
      : 'no port';

  $('#boardFacts').hidden = !(state.port || detected);
  if (usb) {
    $('#factPort').textContent = usb.label;
    $('#factUsb').textContent = `${usb.bridge} (${usb.ids})`;
  }
  $('#factChip').textContent = detected
    ? `${chip.name}${chip.note ? ' — ' + chip.note : ''}`
    : state.board && state.board.error
      ? 'not detected'
      : 'not detected yet';

  const board = state.board || {};
  $('#factBaud').textContent =
    board.via === 'stk500'
      ? `${board.baud} baud`
      : board.via === 'bootloader'
        ? `Caterina ${board.version || '?'}`
        : board.via === 'usb'
          ? 'USB IDs (sketch mode)'
          : '—';

  $('#detectBtn').disabled = !state.port || state.busy;

  $('#connectHint').textContent =
    usb && usb.protocol === 'avr109'
      ? 'Leonardo/Micro: the board restarts into its bootloader for about 8 seconds after a 1200-baud touch, and shows up as a new port. Chrome asks you to allow that port once — after that, uploads can run from a single click.'
      : 'Detection restarts the board once so the bootloader can answer. Close the Arduino IDE Serial Monitor first — only one program can hold the port.';

  // readiness
  const items = [
    ['Firmware loaded', hasFirmware],
    ['Board on a COM port', Boolean(state.port)],
    ['Chip detected', detected && chip.supported],
  ];
  const readiness = $('#readiness');
  readiness.textContent = '';
  for (const [label, met] of items) {
    const li = document.createElement('li');
    li.textContent = label;
    li.classList.toggle('met', Boolean(met));
    readiness.append(li);
  }

  const ready = hasFirmware && Boolean(state.port) && !state.busy;
  $('#uploadBtn').disabled = !ready;
  $('#uploadBtn').title = ready
    ? 'Flash the loaded firmware to the selected board'
    : 'Connect a board first';

  $('#bootloaderBtn').hidden = !state.needsBootloader;

  let hint = 'Connect the board to enable the upload.';
  if (state.flashComplete) hint = 'You have successfully formatted your Arduino Leonardo R3';
  else if (state.busy) hint = 'Talking to the board — keep the cable plugged in.';
  else if (!hasFirmware) hint = 'The firmware did not load — reload the page.';
  else if (!state.port) hint = 'Connect the board so its COM port can be used.';
  else if (state.needsBootloader) hint = 'The bootloader is up — select its port to continue.';
  else if (detected && !chip.supported) hint = chip.reason;
  else if (ready) hint = `Ready to write ${state.firmware.size.toLocaleString()} bytes.`;
  $('#uploadHint').textContent = hint;
}

/* ------------------------------------------------------------- browser */

if (!serialSupported) {
  const badge = $('#supportBadge');
  badge.dataset.state = 'bad';
  badge.textContent = 'no web serial';
  $('#unsupportedBanner').classList.remove('hidden');
  $('#unsupportedReason').textContent = window.isSecureContext
    ? 'This page cannot reach the serial API — it is probably embedded in a preview frame. Open it in its own tab, or use Chrome/Edge on desktop.'
    : 'Web Serial needs a secure origin. Load this page over HTTPS or on http://localhost. This page is on ' + window.location.origin;
  log('Web Serial is unavailable, so no port can be opened from this page.', 'err');
} else {
  const badge = $('#supportBadge');
  badge.dataset.state = 'ok';
  badge.textContent = 'web serial ready';
  log('Web Serial is available. Plug in the Leonardo and grant access to its port.');
}

$('#openTab').addEventListener('click', () => window.open(window.location.href, '_blank', 'noopener'));
$('#clearLog').addEventListener('click', () => {
  logEl.textContent = '';
});

refreshPorts();
render();
