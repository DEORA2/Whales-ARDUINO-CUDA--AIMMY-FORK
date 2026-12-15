// Whales phone remote. Talks only to the Whales PC that served this page: status every 0.7 s, commands on tap.
(() => {
  'use strict';

  const TOKEN_KEY = 'whales-remote-token';
  const POLL_MS = 700;
  const $ = (id) => document.getElementById(id);

  // ---------- pairing secret ----------
  // The QR link carries it after "#k=": the part after # is never sent to any server. It's taken out of the address
  // bar at once, and only replaces a working pairing once Whales has accepted it (a stray or stale link can't unpair).
  let token = null;
  try { token = localStorage.getItem(TOKEN_KEY); } catch { token = null; }

  function tokenFromLink() {
    const match = /[#&]k=([A-Za-z0-9_-]{43})(?:&|$)/.exec(location.hash);
    if (location.hash) history.replaceState(null, '', location.pathname);
    return match ? match[1] : null;
  }

  async function adoptLinkToken(candidate) {
    if (!candidate || candidate === token) return;
    if (!token) {
      token = candidate;
      store(token);
      poll();
      return;
    }
    try {
      const { status } = await request('/api/status', undefined, candidate);
      if (status === 200) {
        token = candidate;
        store(token);
        toast('Paired again');
      } else if (status === 401) {
        toast('That pairing link is out of date: this phone stays paired', true);
      }
    } catch { /* Whales unreachable: keep the pairing we have */ }
    poll();
  }

  window.addEventListener('hashchange', () => adoptLinkToken(tokenFromLink()));

  function store(value) {
    try {
      if (value) localStorage.setItem(TOKEN_KEY, value);
      else localStorage.removeItem(TOKEN_KEY);
    } catch { /* private mode: pairing lasts until the tab closes */ }
  }

  // ---------- requests ----------
  async function request(path, body, useToken = token) {
    const options = { cache: 'no-store', headers: {} };
    if (useToken) options.headers.Authorization = 'Bearer ' + useToken;
    if (body !== undefined) {
      options.method = 'POST';
      options.headers['Content-Type'] = 'application/json';
      options.body = JSON.stringify(body);
    }
    const abort = new AbortController();
    const timeout = setTimeout(() => abort.abort(), 7000);
    options.signal = abort.signal;
    try {
      const response = await fetch(path, options);
      let data = null;
      try { data = await response.json(); } catch { data = null; }
      return { status: response.status, data };
    } finally {
      clearTimeout(timeout);
    }
  }

  // ---------- screens ----------
  function showPair(message, bad) {
    clearTimeout(pollTimer);
    $('app').hidden = true;
    $('pair').hidden = false;
    setLink('connecting', 'Not paired');
    const msg = $('pair-msg');
    msg.textContent = message || '';
    msg.classList.toggle('bad', !!bad);
  }

  function showApp() {
    $('pair').hidden = true;
    $('app').hidden = false;
  }

  function forget(message) {
    token = null;
    store(null);
    lastStatus = null;
    showPair(message, true);
  }

  function setLink(state, text) {
    const link = $('link');
    link.dataset.state = state;
    link.textContent = text;
  }

  let toastTimer = null;
  function toast(text, bad) {
    const el = $('toast');
    el.textContent = text;
    el.classList.toggle('bad', !!bad);
    el.classList.add('show');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => el.classList.remove('show'), 2600);
  }

  // ---------- status ----------
  let pollTimer = null;
  let failures = 0;
  let lastStatus = null;
  let polling = false;

  async function poll() {
    if (!token) { if ($('pair').hidden) showPair(); return; }
    if (polling) return;
    polling = true;
    clearTimeout(pollTimer);
    const sent = token;
    try {
      const { status, data } = await request('/api/status');
      // Forgotten (or re-paired) while this was on its way: its answer no longer applies
      if (token !== sent) return;
      if (status === 401) { forget("This phone isn't paired any more. Pair it again."); return; }
      if (status !== 200 || !data) throw new Error('status ' + status);
      failures = 0;
      setLink('ok', 'Connected');
      showApp();
      render(data);
    } catch {
      failures++;
      setLink(failures > 2 ? 'lost' : 'connecting', failures > 2 ? 'No connection' : 'Connecting');
    } finally {
      polling = false;
    }
    schedule();
  }

  function schedule() {
    clearTimeout(pollTimer);
    if (document.hidden || !token) return;
    pollTimer = setTimeout(poll, failures ? Math.min(5000, POLL_MS * (failures + 1)) : POLL_MS);
  }

  document.addEventListener('visibilitychange', () => {
    if (document.hidden) clearTimeout(pollTimer);
    else if (token) poll();
  });

  function text(id, value) {
    const el = $(id);
    if (el.textContent !== value) el.textContent = value;
  }

  function render(s) {
    if (s.aim === undefined) { text('status', 'Waiting for Whales'); return; }
    lastStatus = s;

    const aimButton = $('aim');
    aimButton.setAttribute('aria-pressed', s.aim ? 'true' : 'false');
    aimButton.textContent = s.aim ? 'On' : 'Off';
    aimButton.disabled = !s.aim && !s.hasModel;
    $('aim-card').classList.toggle('on', !!s.aim);
    text('status', s.status || '');

    text('fps', s.running ? String(s.fps) : '–');
    text('ms', s.modelMs != null ? s.modelMs.toFixed(1) + ' ms' : '–');
    text('engine', s.engine || '–');
    if (s.gpu) {
      const parts = [];
      if (s.gpu.temp != null) parts.push(s.gpu.temp + ' °C');
      if (s.gpu.load != null) parts.push(s.gpu.load + '%');
      text('gpu', parts.length ? parts.join(' · ') : '–');
    } else {
      text('gpu', '–');
    }
    const board = $('board');
    text('board', (s.board?.name || 'No device') + (s.board ? (s.board.connected ? ' · connected' : ' · not connected') : ''));
    board.classList.toggle('good', !!s.board?.connected);
    board.classList.toggle('bad', !s.board?.connected);

    renderModels(s.models || [], s.model, !!s.loading);
    renderConfigs(s.configs || [], s.config);
    renderSliders(s.sliders || []);
  }

  // ---------- models ----------
  let modelList = '';
  let modelPicked = false;

  function fillSelect(select, names, keep) {
    select.replaceChildren(...names.map((name) => {
      const option = document.createElement('option');
      option.value = name;
      option.textContent = name;
      return option;
    }));
    if (keep && names.includes(keep)) select.value = keep;
  }

  function renderModels(models, current, loading) {
    const select = $('model-pick');
    const key = models.join('\n');
    if (key !== modelList) {
      modelList = key;
      fillSelect(select, models, modelPicked ? select.value : null);
    }
    if (!modelPicked && models.includes(current)) select.value = current;
    $('load-model').disabled = models.length === 0 || loading;
    text('model-now', loading ? 'Loading a model…'
      : models.length === 0 ? 'No models in bin\\models'
      : 'Loaded now: ' + (current || 'none'));
  }

  $('model-pick').addEventListener('change', () => { modelPicked = true; });

  // ---------- configs ----------
  let configList = '';
  let configPicked = false;

  function renderConfigs(configs, current) {
    const select = $('config');
    const key = configs.join('\n');
    if (key !== configList) {
      configList = key;
      fillSelect(select, configs, configPicked ? select.value : null);
    }
    if (!configPicked && configs.includes(current)) select.value = current;
    $('load-config').disabled = configs.length === 0;
    text('config-now', configs.length ? 'Loaded now: ' + (current || 'Default') : 'No saved configs in bin\\configs');
  }

  $('config').addEventListener('change', () => { configPicked = true; });

  // ---------- Quick tune ----------
  const sliders = new Map();   // key -> { input, value, spec, lastTouch }

  function decimals(step) { return step < 1 ? Math.round(-Math.log10(step)) : 0; }

  function format(spec, value) {
    const unit = !spec.unit ? '' : spec.unit === '%' ? '%' : ' ' + spec.unit;
    return Number(value).toFixed(decimals(spec.step)) + unit;
  }

  function renderSliders(list) {
    const box = $('sliders');
    const keys = list.map((s) => s.key).join('\n');
    if (box.dataset.keys !== keys) {
      box.dataset.keys = keys;
      sliders.clear();
      box.replaceChildren(...list.map(buildSlider));
    }
    for (const spec of list) {
      const entry = sliders.get(spec.key);
      if (!entry) continue;
      entry.spec = spec;
      entry.input.min = spec.min;
      entry.input.max = spec.max;
      entry.input.step = spec.step;
      // Don't fight a finger that's still on the slider
      if (Date.now() - entry.lastTouch > 1500) {
        entry.input.value = spec.value;
        entry.value.textContent = format(spec, spec.value);
      }
    }
  }

  function buildSlider(spec) {
    const wrap = document.createElement('div');
    wrap.className = 'slider';

    const head = document.createElement('div');
    head.className = 'slider-head';
    const label = document.createElement('label');
    label.textContent = spec.label;
    label.htmlFor = 'slider-' + spec.key.replace(/[^A-Za-z0-9]/g, '');
    const value = document.createElement('span');
    value.className = 'val';
    value.textContent = format(spec, spec.value);
    head.append(label, value);

    const row = document.createElement('div');
    row.className = 'slider-row';
    const minus = document.createElement('button');
    minus.type = 'button';
    minus.textContent = '−';
    minus.setAttribute('aria-label', spec.label + ' down');
    const input = document.createElement('input');
    input.type = 'range';
    input.id = label.htmlFor;
    input.min = spec.min;
    input.max = spec.max;
    input.step = spec.step;
    input.value = spec.value;
    const plus = document.createElement('button');
    plus.type = 'button';
    plus.textContent = '+';
    plus.setAttribute('aria-label', spec.label + ' up');
    row.append(minus, input, plus);
    wrap.append(head, row);

    const entry = { input, value, spec, lastTouch: 0, sendTimer: null, lastSent: 0 };
    sliders.set(spec.key, entry);

    const send = (final) => {
      entry.lastTouch = Date.now();
      clearTimeout(entry.sendTimer);
      const go = () => {
        entry.lastSent = Date.now();
        command({ action: 'set', key: spec.key, value: Number(input.value) }, final);
      };
      // While dragging: at most about 4 updates a second; on release: right away
      if (final || Date.now() - entry.lastSent > 250) go();
      else entry.sendTimer = setTimeout(go, 250);
    };

    input.addEventListener('input', () => {
      entry.lastTouch = Date.now();
      value.textContent = format(entry.spec, input.value);
      send(false);
    });
    input.addEventListener('change', () => send(true));

    const nudge = (direction) => {
      const step = Number(entry.spec.step);
      const next = Math.min(Number(input.max), Math.max(Number(input.min), Number(input.value) + direction * step));
      input.value = next.toFixed(decimals(step));
      value.textContent = format(entry.spec, input.value);
      send(true);
    };
    minus.addEventListener('click', () => nudge(-1));
    plus.addEventListener('click', () => nudge(1));
    return wrap;
  }

  // ---------- commands ----------
  // True when Whales did it
  async function command(body, announce = true) {
    const sent = token;
    let ok = false;
    try {
      const { status, data } = await request('/api/command', body);
      if (token !== sent) return false;
      if (status === 401) { forget("This phone isn't paired any more. Pair it again."); return false; }
      ok = status === 200;
      if (announce || !ok) toast(data?.message || (ok ? 'Done' : "Whales couldn't do that"), !ok);
    } catch {
      toast("Whales didn't answer", true);
    }
    poll();
    return ok;
  }

  $('aim').addEventListener('click', () => {
    const on = !(lastStatus && lastStatus.aim);
    command({ action: 'aim', on });
  });

  // The dropdowns keep the user's pick until Whales has taken it, then follow Whales again
  $('load-model').addEventListener('click', async () => {
    const name = $('model-pick').value;
    if (!name) return;
    if (await command({ action: 'load-model', name })) modelPicked = false;
  });

  $('load-config').addEventListener('click', async () => {
    const name = $('config').value;
    if (!name) return;
    if (await command({ action: 'load-config', name })) configPicked = false;
  });

  $('forget').addEventListener('click', () => {
    if (confirm('Forget this phone? You will need the code or PIN from Whales to pair it again.')) forget('This phone was forgotten.');
  });

  // ---------- pairing by PIN ----------
  let pairing = false;
  $('pair-form').addEventListener('submit', async (event) => {
    event.preventDefault();
    if (pairing) return;   // a double tap would spend two of the PIN's tries
    const pin = $('pin').value.trim();
    const msg = $('pair-msg');
    if (!/^\d{6}$/.test(pin)) {
      msg.textContent = 'Enter the 6 digits Whales shows.';
      msg.classList.add('bad');
      return;
    }
    msg.textContent = 'Pairing…';
    msg.classList.remove('bad');
    pairing = true;
    const button = $('pair-form').querySelector('button');
    button.disabled = true;
    try {
      const { status, data } = await request('/api/pair', { pin }, null);
      if (status === 200 && data && data.token) {
        token = data.token;
        store(token);
        $('pin').value = '';
        msg.textContent = '';
        showApp();
        poll();
      } else {
        msg.textContent = (data && data.message) || 'Pairing failed.';
        msg.classList.add('bad');
      }
    } catch {
      msg.textContent = "Couldn't reach Whales. Is the PC on the same Wi-Fi?";
      msg.classList.add('bad');
    } finally {
      pairing = false;
      button.disabled = false;
    }
  });

  // An iPhone home-screen app keeps its own storage, so it starts unpaired once even after the QR code was scanned in Safari
  if (navigator.standalone === true) $('pair-standalone').hidden = false;

  const linked = tokenFromLink();
  if (linked) adoptLinkToken(linked);
  else if (token) poll();
  else showPair();
})();
