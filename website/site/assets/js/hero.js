// Hero "Live view" illustration. The scene (figures, boxes, confidence values) is made up; the crosshair
// is driven by the ported AimPathController, so its routes and tracking follow the app's rules.
import { AimPathController } from "./paths.js?v=290";

const canvas = document.getElementById("hero-canvas");
const pathLabel = document.querySelector("[data-hero-path]");
if (canvas) initHero();

function initHero() {
  const W = 640, H = 480;
  const ctx = canvas.getContext("2d");
  const reduceMotion = window.matchMedia("(prefers-reduced-motion: reduce)");
  const accent = getComputedStyle(document.documentElement).getPropertyValue("--accent").trim() || "#e0284e";

  const SHOWCASE_PATHS = ["Human", "Cubic Bezier", "Overshoot", "Catmull-Rom", "Spiral", "Ease In-Out", "Elastic", "Adaptive"];
  const FOV_RADIUS = 175;
  const SENSITIVITY = 0.4;
  const HOLD_SECONDS = 0.25;    // keep the target through short drop-outs
  const SWITCH_RADIUS = 36;     // switch only when the crosshair is this close to another target
  const HORIZON = 228;

  // Small deterministic PRNG so the scene looks the same on every load
  let seed = 1337;
  const rand = () => {
    seed = (seed + 0x6d2b79f5) >>> 0;
    let t = seed;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };

  const makeFigure = (i) => {
    const ground = 300 + i * 52 + rand() * 20;
    return {
      id: i,
      x: 90 + rand() * 460,
      ground,
      vx: (rand() < 0.5 ? -1 : 1) * (26 + rand() * 30),
      phase: rand() * Math.PI * 2,
      conf: 0.8 + rand() * 0.15,
      alpha: 1,
      hidden: false,
      timer: 3 + rand() * 4,   // seconds until it next takes cover / comes back
    };
  };
  const figures = [0, 1, 2].map(makeFigure);
  const heightOf = (f) => 70 + (f.ground - HORIZON) * 0.55;

  const boxOf = (f) => {
    const h = heightOf(f);
    const w = h * 0.46;
    return { x: f.x - w / 2, y: f.ground - h - 4, w, h: h + 6 };
  };
  const aimPointOf = (f) => {
    const b = boxOf(f);
    return { x: b.x + b.w / 2, y: b.y + b.h * 0.42 };
  };

  const controller = new AimPathController(7);
  let pathIndex = 0;
  let path = SHOWCASE_PATHS[0];
  const cross = { x: W / 2, y: H / 2 + 20 };
  const trail = [];
  let target = null;
  let lostFor = 0;
  let time = 0;

  const setPath = (p) => {
    path = p;
    if (pathLabel) pathLabel.textContent = p;
  };

  function update(dt) {
    time += dt;

    // Figures walk, sometimes take cover and come back somewhere else
    for (const f of figures) {
      f.timer -= dt;
      if (f.timer <= 0) {
        f.hidden = !f.hidden;
        f.timer = f.hidden ? 0.9 + rand() * 0.8 : 3.5 + rand() * 4;
        if (!f.hidden) {
          f.x = 80 + rand() * 480;
          f.vx = (rand() < 0.5 ? -1 : 1) * (26 + rand() * 30);
        }
      }
      f.alpha += ((f.hidden ? 0 : 1) - f.alpha) * Math.min(1, dt * 8);
      f.x += f.vx * dt;
      if (f.x < 60 || f.x > W - 60) {
        f.vx = -f.vx;
        f.x = Math.min(Math.max(f.x, 60), W - 60);
      }
      f.phase += dt * Math.abs(f.vx) * 0.12;
    }

    const detected = figures.filter((f) => f.alpha > 0.6);
    const inFov = (f) => {
      const a = aimPointOf(f);
      return Math.hypot(a.x - cross.x, a.y - cross.y) <= FOV_RADIUS;
    };

    // Sticky aim: keep the current target while it is seen; hold briefly through drop-outs
    if (target && detected.includes(target) && inFov(target)) {
      lostFor = 0;
      for (const f of detected) {
        if (f === target || !inFov(f)) continue;
        const a = aimPointOf(f);
        if (Math.hypot(a.x - cross.x, a.y - cross.y) < SWITCH_RADIUS) { target = f; break; }
      }
    } else if (target) {
      lostFor += dt;
      if (lostFor > HOLD_SECONDS) {
        target = null;
        controller.reset();
      }
    }

    if (!target) {
      // Pick target: closest to the crosshair, inside the FOV
      let best = null, bestD = Infinity;
      for (const f of detected) {
        if (!inFov(f)) continue;
        const a = aimPointOf(f);
        const d = Math.hypot(a.x - cross.x, a.y - cross.y);
        if (d < bestD) { best = f; bestD = d; }
      }
      if (best) {
        target = best;
        lostFor = 0;
        pathIndex = (pathIndex + 1) % SHOWCASE_PATHS.length;
        setPath(SHOWCASE_PATHS[pathIndex]);
      }
    }

    if (target && lostFor === 0) {
      const a = aimPointOf(target);
      let [mx, my] = controller.nextMove(a.x - cross.x, a.y - cross.y, dt, SENSITIVITY, path);
      mx = Math.min(Math.max(mx, -150), 150);
      my = Math.min(Math.max(my, -150), 150);
      cross.x = Math.min(Math.max(cross.x + mx, 30), W - 30);
      cross.y = Math.min(Math.max(cross.y + my, 60), H - 30);
    } else if (!target) {
      // Nothing to aim at: drift back towards the middle so the FOV keeps finding figures
      cross.x += (W / 2 - cross.x) * Math.min(1, dt * 0.8);
      cross.y += (H / 2 + 20 - cross.y) * Math.min(1, dt * 0.8);
    }

    trail.push({ x: cross.x, y: cross.y });
    if (trail.length > 48) trail.shift();
  }

  // ---------- Drawing ----------
  function roundRect(x, y, w, h, r) {
    ctx.beginPath();
    ctx.moveTo(x + r, y);
    ctx.arcTo(x + w, y, x + w, y + h, r);
    ctx.arcTo(x + w, y + h, x, y + h, r);
    ctx.arcTo(x, y + h, x, y, r);
    ctx.arcTo(x, y, x + w, y, r);
    ctx.closePath();
  }

  function drawBackground() {
    const sky = ctx.createLinearGradient(0, 0, 0, H);
    sky.addColorStop(0, "#1a2129");
    sky.addColorStop(0.47, "#131920");
    sky.addColorStop(0.48, "#0f1418");
    sky.addColorStop(1, "#0a0e11");
    ctx.fillStyle = sky;
    ctx.fillRect(0, 0, W, H);

    // Distant blocks for depth
    ctx.fillStyle = "rgba(255,255,255,0.035)";
    [[30, 150, 90, 78], [140, 176, 60, 52], [420, 160, 110, 68], [548, 120, 70, 108]].forEach(([x, y, w, h]) => ctx.fillRect(x, y, w, h));

    // Floor grid in perspective
    ctx.strokeStyle = "rgba(255,255,255,0.05)";
    ctx.lineWidth = 1;
    const vx = W / 2;
    for (let i = -10; i <= 10; i++) {
      ctx.beginPath();
      ctx.moveTo(vx + i * 18, HORIZON);
      ctx.lineTo(vx + i * 150, H);
      ctx.stroke();
    }
    for (let k = 1; k <= 9; k++) {
      const y = HORIZON + (H - HORIZON) * Math.pow(k / 9, 1.8);
      ctx.beginPath();
      ctx.moveTo(0, y);
      ctx.lineTo(W, y);
      ctx.stroke();
    }
  }

  function drawFigure(f) {
    if (f.alpha < 0.02) return;
    const h = heightOf(f);
    const x = f.x, g = f.ground;
    const swing = Math.sin(f.phase) * 0.18;
    ctx.save();
    ctx.globalAlpha = f.alpha;

    // Shadow
    ctx.fillStyle = "rgba(0,0,0,0.35)";
    ctx.beginPath();
    ctx.ellipse(x, g + 2, h * 0.2, h * 0.035, 0, 0, Math.PI * 2);
    ctx.fill();

    const body = "#3b4651", rim = "#56636f";
    ctx.fillStyle = body;
    ctx.strokeStyle = rim;
    ctx.lineWidth = 1;

    // Legs
    const legW = h * 0.1, legH = h * 0.38, hipY = g - legH;
    for (const s of [-1, 1]) {
      ctx.save();
      ctx.translate(x + s * h * 0.07, hipY);
      ctx.rotate(s * swing);
      roundRect(-legW / 2, 0, legW, legH, legW / 2.5);
      ctx.fill();
      ctx.restore();
    }
    // Torso
    roundRect(x - h * 0.15, g - h * 0.78, h * 0.3, h * 0.44, h * 0.07);
    ctx.fill();
    ctx.stroke();
    // Arms
    for (const s of [-1, 1]) {
      ctx.save();
      ctx.translate(x + s * h * 0.17, g - h * 0.74);
      ctx.rotate(-s * swing * 0.8);
      roundRect(-h * 0.04, 0, h * 0.08, h * 0.34, h * 0.04);
      ctx.fill();
      ctx.restore();
    }
    // Head
    ctx.beginPath();
    ctx.arc(x, g - h * 0.88, h * 0.1, 0, Math.PI * 2);
    ctx.fill();
    ctx.stroke();
    ctx.restore();
  }

  function drawBox(f, isTarget) {
    if (f.alpha < 0.6) return;
    const b = boxOf(f);
    const conf = Math.min(0.99, f.conf + Math.sin(time * 1.7 + f.id * 2) * 0.03);
    const color = isTarget ? accent : "rgba(63,182,196,0.85)";

    ctx.save();
    ctx.globalAlpha = Math.min(1, (f.alpha - 0.6) / 0.3);
    ctx.lineWidth = isTarget ? 2 : 1.25;
    ctx.strokeStyle = color;
    roundRect(b.x, b.y, b.w, b.h, 4);
    ctx.stroke();

    if (isTarget) {
      // Corner brackets for the picked target
      const c = Math.min(14, b.w * 0.3);
      ctx.lineWidth = 3;
      ctx.beginPath();
      ctx.moveTo(b.x - 3, b.y + c); ctx.lineTo(b.x - 3, b.y - 3); ctx.lineTo(b.x + c, b.y - 3);
      ctx.moveTo(b.x + b.w - c, b.y - 3); ctx.lineTo(b.x + b.w + 3, b.y - 3); ctx.lineTo(b.x + b.w + 3, b.y + c);
      ctx.moveTo(b.x + b.w + 3, b.y + b.h - c); ctx.lineTo(b.x + b.w + 3, b.y + b.h + 3); ctx.lineTo(b.x + b.w - c, b.y + b.h + 3);
      ctx.moveTo(b.x + c, b.y + b.h + 3); ctx.lineTo(b.x - 3, b.y + b.h + 3); ctx.lineTo(b.x - 3, b.y + b.h - c);
      ctx.stroke();
    }

    const label = `Enemy: ${(conf * 100).toFixed(1)}%`;
    ctx.font = "600 11px ui-monospace, Consolas, monospace";
    const tw = ctx.measureText(label).width + 10;
    ctx.fillStyle = isTarget ? accent : "rgba(16,40,46,0.9)";
    roundRect(b.x, b.y - 19, tw, 16, 3);
    ctx.fill();
    ctx.fillStyle = isTarget ? "#fff" : "#9fe3ea";
    ctx.fillText(label, b.x + 5, b.y - 7);
    ctx.restore();
  }

  function drawFov() {
    ctx.save();
    ctx.strokeStyle = "rgba(160,170,255,0.35)";
    ctx.lineWidth = 1.25;
    ctx.beginPath();
    ctx.arc(cross.x, cross.y, FOV_RADIUS, 0, Math.PI * 2);
    ctx.stroke();
    ctx.restore();
  }

  function drawTrail() {
    if (trail.length < 2) return;
    ctx.save();
    ctx.lineCap = "round";
    for (let i = 1; i < trail.length; i++) {
      ctx.globalAlpha = (i / trail.length) * 0.7;
      ctx.strokeStyle = accent;
      ctx.lineWidth = 2;
      ctx.beginPath();
      ctx.moveTo(trail[i - 1].x, trail[i - 1].y);
      ctx.lineTo(trail[i].x, trail[i].y);
      ctx.stroke();
    }
    ctx.restore();
  }

  function drawCrosshair() {
    const { x, y } = cross;
    if (target && lostFor === 0) {
      const a = aimPointOf(target);
      ctx.save();
      ctx.setLineDash([4, 5]);
      ctx.strokeStyle = "rgba(224,40,78,0.45)";
      ctx.lineWidth = 1;
      ctx.beginPath();
      ctx.moveTo(x, y);
      ctx.lineTo(a.x, a.y);
      ctx.stroke();
      ctx.restore();
    }
    ctx.save();
    ctx.strokeStyle = "#ffffff";
    ctx.lineWidth = 2;
    ctx.shadowColor = "rgba(0,0,0,0.6)";
    ctx.shadowBlur = 4;
    ctx.beginPath();
    ctx.moveTo(x - 12, y); ctx.lineTo(x - 4, y);
    ctx.moveTo(x + 4, y); ctx.lineTo(x + 12, y);
    ctx.moveTo(x, y - 12); ctx.lineTo(x, y - 4);
    ctx.moveTo(x, y + 4); ctx.lineTo(x, y + 12);
    ctx.stroke();
    ctx.restore();
  }

  function render() {
    const scale = canvas.width / W;
    ctx.setTransform(scale, 0, 0, scale, 0, 0);
    drawBackground();
    const ordered = [...figures].sort((a, b) => a.ground - b.ground);
    ordered.forEach(drawFigure);
    drawFov();
    ordered.forEach((f) => drawBox(f, f === target && lostFor === 0));
    drawTrail();
    drawCrosshair();
  }

  // ---------- Sizing and loop ----------
  function resize() {
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const w = Math.max(1, Math.round(canvas.clientWidth * dpr));
    const h = Math.round(w * H / W);
    if (canvas.width !== w || canvas.height !== h) {
      canvas.width = w;
      canvas.height = h;
      render();
    }
  }
  if ("ResizeObserver" in window) new ResizeObserver(resize).observe(canvas);
  else window.addEventListener("resize", resize);

  let raf = 0, last = 0, visible = true;
  // Set by the page's "Pause animations" button (site.js)
  let userPaused = document.documentElement.classList.contains("motion-paused");
  function frame(now) {
    const dt = last ? Math.min(Math.max((now - last) / 1000, 0.001), 0.05) : 1 / 60;
    last = now;
    update(dt);
    render();
    raf = requestAnimationFrame(frame);
  }
  function start() {
    if (raf || reduceMotion.matches || userPaused || !visible) return;
    last = 0;
    raf = requestAnimationFrame(frame);
  }
  function stop() {
    cancelAnimationFrame(raf);
    raf = 0;
  }
  function still() {
    // One settled frame for reduced motion: run the scene for a moment, then draw it once
    for (let i = 0; i < 150; i++) update(1 / 60);
    render();
  }

  if ("IntersectionObserver" in window) {
    new IntersectionObserver((entries) => {
      visible = entries.some((e) => e.isIntersecting);
      visible ? start() : stop();
    }).observe(canvas);
  }
  reduceMotion.addEventListener?.("change", () => (reduceMotion.matches ? (stop(), still()) : start()));
  document.addEventListener("whales:motion", (e) => {
    userPaused = Boolean(e.detail?.paused);
    if (userPaused) stop();
    else start();
  });

  resize();
  setPath(path);
  if (reduceMotion.matches || userPaused) still();
  else start();
}
