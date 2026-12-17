// Movement path lab: the app's Aim page preview (MainWindow.MovementPreview.cs) drawn on canvases.
import { PATH_NAMES, PREVIEW, simulatePath, describeSimulation, distanceTo } from "./paths.js?v=290";

const pathCanvas = document.getElementById("lab-path");
const chartCanvas = document.getElementById("lab-chart");
const grid = document.getElementById("path-grid");

if (pathCanvas && chartCanvas && grid) initLab();

function initLab() {
  const caption = document.getElementById("lab-caption");
  const sens = document.getElementById("lab-sens");
  const sensOut = document.getElementById("lab-sens-out");
  const smooth = document.getElementById("lab-smooth");
  const smoothAmt = document.getElementById("lab-smooth-amt");
  const smoothAmtOut = document.getElementById("lab-smooth-amt-out");
  const jitter = document.getElementById("lab-jitter");
  const jitterOut = document.getElementById("lab-jitter-out");
  const reduceMotion = window.matchMedia("(prefers-reduced-motion: reduce)");

  const css = getComputedStyle(document.documentElement);
  const accent = css.getPropertyValue("--accent").trim() || "#e0284e";
  const colors = {
    grid: "rgba(255,255,255,0.07)",
    ghost: "rgba(195,205,211,0.25)",
    target: "#e85d5d",
    text: "#eceef1",
    accent,
  };

  const state = {
    path: "Human",
    result: null,
    tick: 0,
    timer: 0,
    visible: false,
    // Set by the page's "Pause animations" button (site.js)
    userPaused: document.documentElement.classList.contains("motion-paused"),
  };
  const isStill = () => reduceMotion.matches || state.userPaused;

  // Path buttons
  for (const name of PATH_NAMES) {
    const li = document.createElement("li");
    const btn = document.createElement("button");
    btn.type = "button";
    btn.className = "path-btn";
    btn.textContent = name;
    btn.dataset.path = name;
    btn.setAttribute("aria-pressed", String(name === state.path));
    li.append(btn);
    grid.append(li);
  }
  grid.addEventListener("click", (e) => {
    const btn = e.target.closest(".path-btn");
    if (!btn) return;
    state.path = btn.dataset.path;
    for (const b of grid.querySelectorAll(".path-btn")) b.setAttribute("aria-pressed", String(b === btn));
    simulate();
  });

  const setFill = (input) => {
    const min = Number(input.min), max = Number(input.max), v = Number(input.value);
    input.style.setProperty("--fill", `${((v - min) / (max - min)) * 100}%`);
  };

  const onInput = () => {
    sensOut.textContent = String(Number(sens.value));
    smoothAmt.disabled = !smooth.checked;
    smoothAmtOut.textContent = String(Number(smoothAmt.value));
    jitterOut.textContent = `${jitter.value} px`;
    [sens, smoothAmt, jitter].forEach(setFill);
    simulate();
  };
  [sens, smooth, smoothAmt, jitter].forEach((el) => el.addEventListener("input", onInput));

  function simulate() {
    const sensitivity = Number(sens.value);
    state.result = simulatePath({
      path: state.path,
      sensitivity,
      smoothing: smooth.checked,
      smoothingAmount: Number(smoothAmt.value),
      jitter: Number(jitter.value),
    });
    state.tick = 0;
    const text = describeSimulation(state.path, sensitivity, state.result);
    caption.replaceChildren();
    const strong = document.createElement("strong");
    strong.textContent = state.path;
    caption.append(strong, document.createTextNode(`${text.what} ${text.detail}`));
    // Without animation, show the finished route straight away.
    draw(isStill() ? state.result.frames.length - 1 : 0);
  }

  // ~30 ticks a second, like the app's DispatcherTimer
  function advance() {
    const frames = state.result?.frames;
    if (!frames?.length) return;
    state.tick++;
    const last = frames.length - 1;
    const framesPerTick = Math.max(1, Math.ceil(last / PREVIEW.playbackTicks));
    const playTicks = Math.ceil(last / framesPerTick);
    if (state.tick > playTicks + PREVIEW.holdTicksAtEnd) state.tick = 0;
    draw(Math.min(state.tick * framesPerTick, last));
  }

  function start() {
    if (state.timer || isStill()) return;
    state.timer = window.setInterval(advance, 33);
  }
  function stop() {
    window.clearInterval(state.timer);
    state.timer = 0;
  }

  function draw(upTo) {
    drawPath(upTo);
    drawChart(upTo);
  }

  function prepare(canvas, logicalW, logicalH) {
    const ctx = canvas.getContext("2d");
    const sx = canvas.width / logicalW, sy = canvas.height / logicalH;
    ctx.setTransform(sx, 0, 0, sy, 0, 0);
    ctx.clearRect(0, 0, logicalW, logicalH);
    return ctx;
  }

  function polyline(ctx, pts) {
    ctx.beginPath();
    pts.forEach((p, i) => (i ? ctx.lineTo(p.x, p.y) : ctx.moveTo(p.x, p.y)));
    ctx.stroke();
  }

  function drawPath(upTo) {
    const { width: W, height: H, start, target } = PREVIEW;
    const frames = state.result.frames;
    const ctx = prepare(pathCanvas, W, H);

    ctx.lineWidth = 1;
    ctx.strokeStyle = colors.grid;
    for (let gx = 20; gx < W; gx += 40) { ctx.beginPath(); ctx.moveTo(gx + 0.5, 0); ctx.lineTo(gx + 0.5, H); ctx.stroke(); }
    for (let gy = 10; gy < H; gy += 40) { ctx.beginPath(); ctx.moveTo(0, gy + 0.5); ctx.lineTo(W, gy + 0.5); ctx.stroke(); }

    // Target
    ctx.strokeStyle = colors.target;
    ctx.lineWidth = 1.5;
    ctx.beginPath(); ctx.arc(target.x, target.y, 9, 0, Math.PI * 2); ctx.stroke();
    ctx.fillStyle = colors.target;
    ctx.beginPath(); ctx.arc(target.x, target.y, 2.5, 0, Math.PI * 2); ctx.fill();

    // Whole route faintly, then the part travelled so far
    ctx.setLineDash([3, 3]);
    ctx.strokeStyle = colors.ghost;
    ctx.lineWidth = 1;
    polyline(ctx, frames);
    ctx.setLineDash([]);

    ctx.strokeStyle = colors.accent;
    ctx.lineWidth = 2;
    ctx.lineJoin = "round";
    ctx.lineCap = "round";
    polyline(ctx, frames.slice(0, upTo + 1));

    ctx.fillStyle = colors.accent;
    ctx.globalAlpha = 0.55;
    for (let i = 1; i <= upTo; i++) {
      ctx.beginPath(); ctx.arc(frames[i].x, frames[i].y, 2, 0, Math.PI * 2); ctx.fill();
    }
    ctx.globalAlpha = 1;

    // Start marker and the crosshair
    ctx.fillStyle = colors.ghost;
    ctx.beginPath(); ctx.arc(start.x, start.y, 3, 0, Math.PI * 2); ctx.fill();

    const c = frames[upTo];
    ctx.strokeStyle = colors.text;
    ctx.lineWidth = 1.5;
    ctx.beginPath();
    ctx.moveTo(c.x - 8, c.y); ctx.lineTo(c.x - 3, c.y);
    ctx.moveTo(c.x + 3, c.y); ctx.lineTo(c.x + 8, c.y);
    ctx.moveTo(c.x, c.y - 8); ctx.lineTo(c.x, c.y - 3);
    ctx.moveTo(c.x, c.y + 3); ctx.lineTo(c.x, c.y + 8);
    ctx.stroke();
  }

  function drawChart(upTo) {
    const { width: W, chartHeight: H, start, target } = PREVIEW;
    const { frames, settledFrame } = state.result;
    const ctx = prepare(chartCanvas, W, H);

    const startDist = Math.max(distanceTo(start, target), 1);
    const count = Math.max(frames.length - 1, 1);
    const top = 4, bottom = H - 4;
    let peak = startDist;
    for (const p of frames) peak = Math.max(peak, distanceTo(p, target));
    const map = (i) => ({
      x: 4 + (W - 8) * i / count,
      y: bottom - (bottom - top) * distanceTo(frames[i], target) / peak,
    });

    ctx.strokeStyle = colors.ghost;
    ctx.lineWidth = 1;
    ctx.beginPath(); ctx.moveTo(4, bottom); ctx.lineTo(W - 4, bottom); ctx.stroke();

    const all = frames.map((_, i) => map(i));
    ctx.setLineDash([3, 3]);
    polyline(ctx, all);
    ctx.setLineDash([]);

    ctx.strokeStyle = colors.accent;
    ctx.lineWidth = 2;
    ctx.lineJoin = "round";
    polyline(ctx, all.slice(0, upTo + 1));

    const head = all[upTo];
    ctx.fillStyle = colors.accent;
    ctx.beginPath(); ctx.arc(head.x, head.y, 3, 0, Math.PI * 2); ctx.fill();

    if (settledFrame > 0) {
      const sx = 4 + (W - 8) * settledFrame / count;
      ctx.strokeStyle = colors.ghost;
      ctx.setLineDash([2, 3]);
      ctx.beginPath(); ctx.moveTo(sx, top); ctx.lineTo(sx, bottom); ctx.stroke();
      ctx.setLineDash([]);
    }
  }

  // Only animate while the lab is on screen and the tab is visible
  if ("IntersectionObserver" in window) {
    new IntersectionObserver((entries) => {
      state.visible = entries.some((e) => e.isIntersecting);
      state.visible && !document.hidden ? start() : stop();
    }).observe(pathCanvas);
  } else {
    state.visible = true;
  }
  document.addEventListener("visibilitychange", () => {
    document.hidden || !state.visible ? stop() : start();
  });
  reduceMotion.addEventListener?.("change", () => {
    if (isStill()) stop(); else if (state.visible) start();
    simulate();
  });
  document.addEventListener("whales:motion", (e) => {
    state.userPaused = Boolean(e.detail?.paused);
    if (state.userPaused) {
      stop();
      if (state.result) draw(state.result.frames.length - 1);
    } else if (state.visible && !document.hidden) {
      start();
    }
  });

  onInput();
  if (!("IntersectionObserver" in window)) start();
}
