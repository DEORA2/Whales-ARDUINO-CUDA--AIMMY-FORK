// Movement paths and aim controller, ported from Whales v2.6.1:
//   Aimmy2/InputLogic/PathShapes.cs        (PathShapes, AimPathController)
//   Aimmy2/MainWindow.MovementPreview.cs   (SimulateMovementPath, caption)
// The maths is kept line for line. The one deliberate difference: C#'s System.Random is replaced by a
// seeded mulberry32, so the "Human" path's random curve and the jitter values differ from the app's
// exact numbers while following the same rules.

export const CLASSIC = "Classic";

export const PATH_NAMES = [
  "Classic", "Linear", "Cubic Bezier", "Catmull-Rom", "Sine Wave", "Zigzag", "Perlin Noise",
  "Spiral", "Ease In-Out", "Smooth Step", "Exponential", "Overshoot", "Elastic", "Bounce",
  "Reaction Delay", "Horizontal First", "Adaptive", "Human",
];

export const PATH_DESCRIPTIONS = {
  "Classic": "The old behaviour: each frame covers the same share of the remaining distance. Fast start, slow finish, straight line.",
  "Linear": "Straight line at a constant speed.",
  "Cubic Bezier": "One smooth arc that bows out to the side and curves in.",
  "Catmull-Rom": "A smooth S-curve that bends one way, then the other.",
  "Sine Wave": "Waves side to side twice on the way in.",
  "Zigzag": "Sharp side-to-side zigzags on the way in.",
  "Perlin Noise": "A natural, slightly wandering line, like an unsteady hand.",
  "Spiral": "Swings past and spirals in around the target.",
  "Ease In-Out": "Straight line that starts gently, speeds up, then slows into the target.",
  "Smooth Step": "Moves in three smooth steps with small pauses: a big jump, a correction, then a final nudge.",
  "Exponential": "Straight line that starts very slowly and accelerates into the target.",
  "Overshoot": "Flies a little past the target, then pulls back onto it.",
  "Elastic": "Springs past the target and wobbles back and forth before settling.",
  "Bounce": "Hits the target, bounces back off it a few times, then settles.",
  "Reaction Delay": "Waits a moment like a human reacting, then moves quickly.",
  "Horizontal First": "Moves sideways first, then up or down (an L-shape).",
  "Adaptive": "Quick and straight for short moves, slower with a gentle curve for long ones.",
  "Human": "A fast, slightly curved flick that lands just short, then a slow correction. The curve changes each time.",
};

const clamp = (v, lo, hi) => Math.min(Math.max(v, lo), hi);
const hypot = (x, y) => Math.sqrt(x * x + y * y);

/** Seeded PRNG standing in for System.Random. */
export function mulberry32(seed) {
  let a = seed >>> 0;
  const nextDouble = () => {
    a = (a + 0x6d2b79f5) >>> 0;
    let t = a;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
  return {
    nextDouble,
    /** Like Random.Next(): 0 .. 2^31-2 */
    next: () => Math.floor(nextDouble() * 2147483647),
    /** Like Random.Next(min, maxExclusive) / Random.Next(maxExclusive) */
    nextRange: (min, maxExclusive) => min + Math.floor(nextDouble() * (maxExclusive - min)),
  };
}

export const isRoutePath = (path) => path !== CLASSIC && Object.prototype.hasOwnProperty.call(PATH_DESCRIPTIONS, path);

/** How much longer than the base time this path takes (some need room to show their shape). */
export function durationScale(path, distance) {
  switch (path) {
    case "Elastic": case "Bounce": return 1.8;
    case "Spiral": return 1.6;
    case "Smooth Step": return 1.5;
    case "Horizontal First": return 1.4;
    case "Reaction Delay": case "Sine Wave": case "Zigzag": case "Perlin Noise": return 1.3;
    case "Catmull-Rom": case "Overshoot": case "Human": return 1.2;
    case "Adaptive": return clamp(0.45 + distance / 350.0, 0.45, 1.6);
    default: return 1.0;
  }
}

/** Offset from the starting crosshair position at progress p, in screen pixels. */
export function offset(path, p, startX, startY, side, seed) {
  p = clamp(p, 0, 1);

  if (path === "Horizontal First") {
    return [startX * easeInOutSine(clamp(p / 0.55, 0, 1)),
            startY * easeInOutSine(clamp((p - 0.45) / 0.55, 0, 1))];
  }

  const [along, lateral] = route(path, p, side, seed, hypot(startX, startY));
  // Along = direction of the target; lateral = 90 degrees to the left of it
  return [startX * along - startY * lateral,
          startY * along + startX * lateral];
}

function route(path, p, side, seed, distance) {
  switch (path) {
    case "Cubic Bezier": {
      const u = 1 - p;
      const along = 3 * u * u * p * 0.2 + 3 * u * p * p * 0.75 + p * p * p;
      const lateral = 3 * u * u * p * 0.4 + 3 * u * p * p * 0.2;
      return [along, side * lateral];
    }
    case "Catmull-Rom":
      return catmullRomS(p, side);
    case "Sine Wave":
      return [p, side * 0.09 * Math.sin(4 * Math.PI * p)];
    case "Zigzag":
      return [p, side * 0.08 * zigzagWave(p)];
    case "Perlin Noise": {
      const envelope = Math.sin(Math.PI * p);
      return [p + 0.04 * noise1D(p * 4 + 50, seed) * envelope,
              0.12 * noise1D(p * 4, seed) * envelope];
    }
    case "Spiral": {
      const angle = side * 1.75 * Math.PI * p;
      const radius = (1 - p) * (1 - p);
      return [1 - radius * Math.cos(angle), -0.45 * radius * Math.sin(angle)];
    }
    case "Ease In-Out":
      return [easeInOutSine(p), 0];
    case "Smooth Step":
      return [threeSteps(p), 0];
    case "Exponential":
      return [(Math.exp(4 * p) - 1) / (Math.exp(4) - 1), 0];
    case "Overshoot": {
      const c1 = 1.70158, c3 = c1 + 1;
      const q = p - 1;
      return [1 + c3 * q * q * q + c1 * q * q, 0];
    }
    case "Elastic":
      return [1 - Math.pow(2, -8 * p) * Math.cos(4 * Math.PI * p), 0];
    case "Bounce":
      return [easeOutBounce(p), 0];
    case "Reaction Delay":
      return [p < 0.35 ? 0 : easeOutCubic((p - 0.35) / 0.65), 0];
    case "Adaptive": {
      const curve = 0.12 * clamp((distance - 80) / 320, 0, 1);
      return [easeOutCubic(p), side * curve * Math.sin(Math.PI * p)];
    }
    case "Human": {
      const random = mulberry32(seed);
      const curve = 0.04 + random.nextDouble() * 0.07;
      const reach = 0.9 + random.nextDouble() * 0.05;
      const along = p < 0.6
        ? reach * easeOutQuad(p / 0.6)
        : reach + (1 - reach) * smoothStep((p - 0.6) / 0.4);
      const lateral = side * curve * Math.sin(Math.PI * Math.min(p / 0.6, 1))
        + 0.015 * noise1D(p * 5, seed) * Math.sin(Math.PI * p);
      return [along, lateral];
    }
    case "Linear":
    default:
      return [p, 0];
  }
}

const easeInOutSine = (p) => -(Math.cos(Math.PI * p) - 1) / 2;
const easeOutCubic = (p) => 1 - Math.pow(1 - p, 3);
const easeOutQuad = (p) => 1 - (1 - p) * (1 - p);
const smoothStep = (p) => p * p * (3 - 2 * p);

function threeSteps(p) {
  if (p < 0.4) return 0.72 * smoothStep(p / 0.4);
  if (p < 0.7) return 0.72 + 0.22 * smoothStep((p - 0.4) / 0.3);
  return 0.94 + 0.06 * smoothStep((p - 0.7) / 0.3);
}

function easeOutBounce(p) {
  const n1 = 7.5625, d1 = 2.75;
  if (p < 1 / d1) return n1 * p * p;
  if (p < 2 / d1) { p -= 1.5 / d1; return n1 * p * p + 0.75; }
  if (p < 2.5 / d1) { p -= 2.25 / d1; return n1 * p * p + 0.9375; }
  p -= 2.625 / d1;
  return n1 * p * p + 0.984375;
}

function zigzagWave(p) {
  const corners = [0, 1, -1, 1, -1, 0];
  const position = p * 5;
  const index = Math.min(Math.trunc(position), 4);
  const frac = position - index;
  return corners[index] + (corners[index + 1] - corners[index]) * frac;
}

function catmullRomS(p, side) {
  const points = [
    [-0.3, -0.18 * side], [0, 0], [0.3, 0.18 * side], [0.7, -0.15 * side], [1, 0], [1.3, 0.15 * side],
  ];
  const position = p * 3;
  const segment = Math.min(Math.trunc(position), 2);
  const t = position - segment;
  const [p0, p1, p2, p3] = [points[segment], points[segment + 1], points[segment + 2], points[segment + 3]];
  const spline = (a, b, c, d) =>
    0.5 * (2 * b + (-a + c) * t + (2 * a - 5 * b + 4 * c - d) * t * t + (-a + 3 * b - 3 * c + d) * t * t * t);
  return [spline(p0[0], p1[0], p2[0], p3[0]), spline(p0[1], p1[1], p2[1], p3[1])];
}

/** Smooth 1D gradient noise in roughly -1..1. */
function noise1D(x, seed) {
  const i = Math.floor(x);
  const f = x - i;
  const g0 = gradient(i, seed), g1 = gradient(i + 1, seed);
  const u = f * f * f * (f * (f * 6 - 15) + 10);
  return 2 * ((1 - u) * g0 * f + u * g1 * (f - 1));
}

// Same 32-bit wrapping integer hash as the C# unchecked block
function gradient(i, seed) {
  let h = (Math.imul(i, 374761393) + Math.imul(seed, 668265263)) >>> 0;
  h = Math.imul(h ^ (h >>> 13), 1274126177) >>> 0;
  h = (h ^ (h >>> 16)) >>> 0;
  return (h & 0xffff) / 32767.5 - 1.0;
}

/**
 * Turns a path into per-frame mouse moves: an aim point travels along the route over a time set by the
 * sensitivity and the crosshair is pulled towards it; once the route finishes it tracks like Classic.
 */
export class AimPathController {
  static MinRouteDistance = 12;
  static LeadCap = 0.3;
  static SettleSeconds = 0.12;
  static DivergeRatio = 1.5;
  static DivergeSlack = 20;
  static ReferenceFps = 144;
  // Sensitivity -> share of the remaining distance moved per 144 FPS frame, joined log-linearly
  static SpeedScale = [[0, 1.0], [0.70, 0.09], [0.91, 0.04], [0.97, 0.015], [1.0, 0.002]];
  // Inside this many pixels of the target the share eases off, down to the floor at the centre
  static SoftZonePixels = 10;
  static SoftZoneFloor = 0.3;

  constructor(seed) {
    this.random = mulberry32(seed);
    this.routing = false;
    this.hasLast = false;
    this.path = "";
    this.progress = 0;
    this.duration = 0;
    this.startX = 0;
    this.startY = 0;
    this.side = 1;
    this.seed = 0;
    this.lastErrorX = 0;
    this.lastErrorY = 0;
    this.steadySeconds = 0;
  }

  /** True while a route is being followed (for display only). */
  get isRouting() { return this.routing; }

  reset() {
    this.routing = false;
    this.hasLast = false;
    this.steadySeconds = 0;
  }

  /** Share of the remaining distance the aim moves per frame at 144 FPS for this sensitivity. */
  static shareAt144Fps(sensitivity) {
    const points = AimPathController.SpeedScale;
    const s = clamp(sensitivity, 0, 1);
    for (let i = 1; i < points.length; i++) {
      const [s0, a0] = points[i - 1];
      const [s1, a1] = points[i];
      if (s <= s1) {
        const t = (s - s0) / (s1 - s0);
        return Math.exp(Math.log(a0) + t * (Math.log(a1) - Math.log(a0)));
      }
    }
    return points[points.length - 1][1];
  }

  /** The error with the on-target ease applied (units per screen pixel: x, y). */
  static easeOnTarget(ex, ey, unitsPerPixelX = 1, unitsPerPixelY = 1) {
    const C = AimPathController;
    const px = ex / Math.max(1e-6, unitsPerPixelX), py = ey / Math.max(1e-6, unitsPerPixelY);
    const share = clamp(C.SoftZoneFloor + (1 - C.SoftZoneFloor) * hypot(px, py) / C.SoftZonePixels, C.SoftZoneFloor, 1);
    return [ex * share, ey * share];
  }

  /** Share to move this frame: the sensitivity's share at 144 FPS and below, the same speed per second above it. */
  frameGain(sensitivity, dt) {
    const keep = 1 - AimPathController.shareAt144Fps(sensitivity);
    const frames = clamp(dt, 0.001, 1 / AimPathController.ReferenceFps) * AimPathController.ReferenceFps;
    return 1 - Math.pow(keep, frames);
  }

  /** The move for this frame (screen pixels, before smoothing/clamping) towards the target at error ex, ey. */
  nextMove(ex, ey, dt, sensitivity, path) {
    const C = AimPathController;
    const distance = hypot(ex, ey);
    let moveX, moveY;

    const trackGain = this.frameGain(sensitivity, dt);

    if (!isRoutePath(path)) {
      this.routing = false;
      moveX = ex * trackGain;
      moveY = ey * trackGain;
      this.remember(ex, ey);
      return [moveX, moveY];
    }

    const step = clamp(dt, 0.001, 0.05);
    const change = this.hasLast ? hypot(ex - this.lastErrorX, ey - this.lastErrorY) : 0;
    const lastDistance = hypot(this.lastErrorX, this.lastErrorY);

    const jumped = this.hasLast && change > Math.max(80, 0.75 * lastDistance);
    const wasSteady = this.steadySeconds >= C.SettleSeconds;

    if (!this.routing) {
      this.steadySeconds = this.hasLast && change < Math.max(30, 0.3 * lastDistance) ? this.steadySeconds + step : 0;
    }

    if (this.routing) {
      if (jumped || path !== this.path || distance > C.DivergeRatio * hypot(this.startX, this.startY) + C.DivergeSlack) {
        this.routing = false;
        this.steadySeconds = 0;
      }
    } else if (distance >= C.MinRouteDistance && (!this.hasLast || (jumped && wasSteady))) {
      this.startRoute(ex, ey, distance, sensitivity, path);
      this.steadySeconds = 0;
    }
    this.path = this.routing ? this.path : path;

    if (this.routing && trackGain > 0) {
      const routeGain = trackGain;
      this.progress = Math.min(1, this.progress + step / this.duration);
      const lagSeconds = Math.min((1 - routeGain) / routeGain * step, C.LeadCap * this.duration);
      const aimProgress = Math.min(1, this.progress + lagSeconds / this.duration);

      const [offsetX, offsetY] = offset(path, aimProgress, this.startX, this.startY, this.side, this.seed);
      const aimErrorX = this.startX - offsetX, aimErrorY = this.startY - offsetY;
      moveX = (ex - aimErrorX) * routeGain;
      moveY = (ey - aimErrorY) * routeGain;

      if (aimProgress >= 1) this.routing = false;
    } else {
      moveX = ex * trackGain;
      moveY = ey * trackGain;
    }

    this.remember(ex, ey);
    return [moveX, moveY];
  }

  startRoute(ex, ey, distance, sensitivity, path) {
    this.routing = true;
    this.path = path;
    this.progress = 0;
    this.startX = ex;
    this.startY = ey;
    this.seed = this.random.next();
    this.side = path === "Human" ? (this.random.nextRange(0, 2) === 0 ? -1 : 1) : 1;
    this.duration = AimPathController.baseDuration(sensitivity) * durationScale(path, distance);
  }

  /** Time for a route: how long plain tracking at this sensitivity takes to cover 95% of the distance at 144 FPS. */
  static baseDuration(sensitivity) {
    const keep = clamp(1 - AimPathController.shareAt144Fps(sensitivity), 0.001, 0.998);
    const frames = Math.log(0.05) / Math.log(keep);
    return clamp(frames / 144.0, 0.035, 1.2);
  }

  remember(ex, ey) {
    this.hasLast = true;
    this.lastErrorX = ex;
    this.lastErrorY = ey;
  }
}

// ---- Aim page preview simulation (MainWindow.MovementPreview.cs) ----

export const PREVIEW = Object.freeze({
  width: 420,
  height: 170,
  chartHeight: 64,
  maxFrames: 400,
  holdTicksAtEnd: 36,
  playbackTicks: 75,
  start: Object.freeze({ x: 50, y: 112 }),
  target: Object.freeze({ x: 330, y: 62 }),
});

const dist = (a, b) => hypot(a.x - b.x, a.y - b.y);

/**
 * Runs the same per-frame maths as the app's preview: path step, smoothing, the 150 px cap,
 * vertical aspect scaling, whole-pixel sends and jitter, on a still target.
 */
// unitsPerPixel: aim units per real screen pixel (screen size / model size), here a 1920x1080 screen and a 640 model
export function simulatePath({ path, sensitivity, smoothing, smoothingAmount, jitter, fps = 144, aspect = 16 / 9, unitsPerPixelX = 3, unitsPerPixelY = 1.6875 }) {
  const random = mulberry32(7);
  const controller = new AimPathController(7);
  const frameSeconds = 1.0 / fps;
  const { start, target, maxFrames } = PREVIEW;

  const frames = [];
  let settledFrame = -1;
  let x = start.x, y = start.y;
  let previousX = 0, previousY = 0, remainderX = 0, remainderY = 0;
  frames.push({ x, y });

  for (let frame = 1; frame <= maxFrames; frame++) {
    let errorX = target.x - x;
    let errorY = target.y - y;
    if (Math.abs(errorX) < 1) errorX = 0;
    if (Math.abs(errorY) < 1) errorY = 0;
    [errorX, errorY] = AimPathController.easeOnTarget(errorX, errorY, unitsPerPixelX, unitsPerPixelY);

    let [moveX, moveY] = controller.nextMove(errorX, errorY, frameSeconds, sensitivity, path);

    if (smoothing) {
      moveX = moveX * smoothingAmount + previousX * (1 - smoothingAmount);
      moveY = moveY * smoothingAmount + previousY * (1 - smoothingAmount);
    }
    previousX = moveX;
    previousY = moveY;

    moveX = clamp(moveX, -150, 150);
    moveY = clamp(moveY, -150, 150) / aspect;

    const totalX = moveX + remainderX, totalY = moveY + remainderY;
    let sendX = Math.trunc(totalX), sendY = Math.trunc(totalY);
    remainderX = totalX - sendX;
    remainderY = totalY - sendY;

    if (jitter > 0) {
      sendX += random.nextRange(-jitter, jitter + 1);
      sendY += random.nextRange(-jitter, jitter + 1);
    }

    x += sendX;
    y += sendY;
    frames.push({ x, y });

    const close = dist({ x, y }, target) <= 2;
    if (close && settledFrame < 0) settledFrame = frame;
    else if (!close) settledFrame = -1;

    if (settledFrame > 0 && frame - settledFrame >= 8) break;
  }

  return { frames, settledFrame };
}

/** Same wording as the app's caption under the preview. */
export function describeSimulation(path, sensitivity, result, fps = 144) {
  const { frames, settledFrame } = result;
  const { target, maxFrames } = PREVIEW;
  const sens = formatNumber(sensitivity);
  const what = PATH_DESCRIPTIONS[path] ?? "";

  if (settledFrame > 0) {
    return {
      what,
      detail: `At sensitivity ${sens} it is on target after ${settledFrame} frames ` +
        `(about ${Math.round(settledFrame / fps * 1000)} ms at ${fps} FPS), then tracks it the same way for every path. ` +
        "Played back slowed down, on a target that isn't moving.",
    };
  }

  const window = frames.slice(Math.max(0, frames.length - 30));
  const firstGap = dist(window[0], target);
  const lastGap = dist(window[window.length - 1], target);
  const centre = {
    x: window.reduce((s, p) => s + p.x, 0) / window.length,
    y: window.reduce((s, p) => s + p.y, 0) / window.length,
  };
  const wander = Math.max(...window.map((p) => dist(p, centre)));
  const furthest = Math.max(...window.map((p) => dist(p, target)));
  // A slow approach gains little in 30 frames: look further back
  const earlierGap = dist(frames[Math.max(0, frames.length - 150)], target);
  const closing = lastGap < firstGap * 0.85 || (lastGap < earlierGap - 0.5 && furthest <= firstGap + 0.5);
  const status = closing
    ? `still closing in, ${Math.round(lastGap)} px away after ${maxFrames} frames. A lower sensitivity gets there faster.`
    : wander < 3
      ? `stopped about ${Math.round(lastGap)} px from the target instead of on it.`
      : `still moving around within ${Math.round(furthest)} px of the target after ${maxFrames} frames.`;
  return { what, detail: `At sensitivity ${sens} it is ${status} Played back slowed down, on a target that isn't moving.` };
}

function formatNumber(v) {
  // C# "0.##"
  return String(Math.round(v * 100) / 100);
}

export function distanceTo(p, q) { return dist(p, q); }
