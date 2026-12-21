// Which Whales build fits the visitor's graphics card, from the GPU name the browser gives WebGL. Windows only; the
// name never leaves the page. Browsers on laptops with two GPUs usually draw on the integrated one, so an Intel or
// AMD integrated GPU only gets a hint, never a firm recommendation.

const VENDOR_WORD = /^(nvidia|amd|ati|intel|google|microsoft|qualcomm|apple|arm)\b/i;
const SOFTWARE = /swiftshader|llvmpipe|softpipe|basic render|software|virtualbox|vmware|parallels|citrix|remotefx|mesa offscreen/i;

/** "ANGLE (NVIDIA, NVIDIA GeForce RTX 4080 Laptop GPU (0x000027E0) Direct3D11 vs_5_0 ps_5_0, D3D11)" -> "NVIDIA GeForce RTX 4080 Laptop GPU" */
export function gpuName(renderer) {
  let name = String(renderer || "").trim();
  const angle = /^ANGLE \((.*)\)$/i.exec(name);
  if (angle) {
    const parts = angle[1].split(/,\s*/);
    name = parts.length > 1 && VENDOR_WORD.test(parts[0]) ? parts[1] : parts[0];
  }
  return name
    .replace(/\s*\(0x[0-9a-f]+\)/gi, "")
    .replace(/\s+(Direct3D|D3D|OpenGL|Vulkan|Metal)\S*.*$/i, "")
    .replace(/\s+vs_\d_\d.*$/i, "")
    .replace(/\s+/g, " ")
    .trim()
    .slice(0, 80);
}

// The model number of a GeForce name and its mobile letters: "GT 650M" -> 650 "M", "920MX" -> 920 "MX",
// "GeForce 9800 GT" -> 9800, "GTX 750 Ti" -> 750
const GEFORCE_NUMBER = /\b(?:GeForce\s*(?:(?:GTX|GTS|GT|GS|Go|G)\s*)?|(?:GTX|GTS|GT)\s*)(\d{3,4})(?!\d)(?:\s*(MX|M|A)(?![a-z]))?/i;

/**
 * Whether the CUDA build (ONNX Runtime 1.32 on CUDA 13) runs on this NVIDIA card. It has code for compute capability
 * 7.5, 8.x and 12.x only (the app's CudaDevices.RunsCudaBuild): Turing and newer, so the GTX 16 and RTX 20, 30, 40
 * and 50 series and the workstation cards of those generations. "ok" for those; "old" for the cards it has no code
 * for: Maxwell, Pascal and older (GTX 900 and 10 series, GT 1030, MX 110 to 350, Quadro K, M and P), Volta (TITAN V,
 * Quadro GV100, Tesla V100) and the compute 9 to 11 data-centre cards (H100, H200, B200); "unsure" when the name
 * doesn't say which generation it is (no model number).
 */
function nvidiaSupport(name) {
  if (/\bRTX\b/i.test(name)) return "ok"; // RTX 20 to 50, TITAN RTX, Quadro RTX, RTX A and Ada workstation cards
  if (/\bTITAN\b/i.test(name)) return "old"; // GTX TITAN to TITAN Xp (Kepler to Pascal) and TITAN V (Volta)
  const mx = /\bMX\s*(\d{3})\b/i.exec(name);
  if (mx) return Number(mx[1]) >= 400 ? "ok" : "old"; // MX 450, 550 and 570 are Turing and Ampere; MX 110 to 350 older

  // Quadro K, M and P (Kepler, Maxwell, Pascal), GP100 and GV100, Fermi's Quadro 600 to 6000 and the FX cards
  if (/\bQuadro\s*(K|M|P|GP|GV|FX\b|\d)/i.test(name)) return "old";
  if (/\bNVS\s*\d{3,4}/i.test(name)) return "old"; // Fermi to Maxwell (NVS 810)
  if (/\bTesla\s*[KCSMPV]\d/i.test(name) || /\bGRID\s*[KM]\d/i.test(name) || /\bION\b/i.test(name)) return "old";
  if (/\bG?[HB]\d{2,3}\b/i.test(name)) return "old"; // H100, H200, GH200, B200: compute 9 to 11, no code in this build
  if (/\bT\d{1,4}\b/i.test(name)) return "ok"; // Turing: T400 to T1200, Quadro T1000/T2000, Tesla T4
  if (/\b(Quadro|Tesla|GRID)\b/i.test(name)) return "unsure";

  const geforce = GEFORCE_NUMBER.exec(name);
  if (!geforce) return /GeForce|\bGTX?\b|\bGTS\b/i.test(name) ? "unsure" : "ok"; // A2 to A100, L4, L40: Ampere, Ada
  const number = Number(geforce[1]);
  if (number >= 6000) return "old"; // GeForce 6, 7, 8 and 9 series (9800 GT, 8600M GT)
  if (number >= 1600) return "ok"; // GTX 1630, 1650 and 1660 (Turing)
  return "old"; // GeForce 200 to 900, GT 1030 and GTX 1050 to 1080 Ti, desktop and mobile (Pascal and older)
}

/**
 * build: "cuda", "directml" or null (no recommendation). confident: false for integrated GPUs, which may sit next to
 * an NVIDIA card the browser doesn't use. An NVIDIA card the CUDA build can't run (older than the GTX 16 and RTX 20
 * series) gets a firm DirectML recommendation; one whose name doesn't tell its generation gets no recommendation
 * rather than a wrong one.
 */
export function classifyGpu(renderer, vendor = "", platform = "") {
  const none = (reason) => ({ build: null, confident: false, gpu: "", reason });
  if (!/^win/i.test(String(platform || ""))) return none("not-windows");
  const raw = String(renderer || "").trim();
  if (!raw) return none("unknown");
  // Firefox (and privacy settings) replace the real name with a bucket like "..., or similar"
  if (/or similar\)?\s*$/i.test(raw) || /^mozilla$/i.test(raw)) return none("sanitized");
  if (SOFTWARE.test(raw)) return none("software");

  const gpu = gpuName(raw);
  const all = `${raw} ${vendor || ""}`;
  if (!gpu) return none("unknown");

  if (/nvidia|geforce|quadro|tesla|titan|\bRTX\b|\bGTX\b/i.test(all)) {
    const support = nvidiaSupport(gpu);
    // The CUDA build has no code for these cards at all, so DirectML is a firm recommendation
    if (support === "old") return { build: "directml", confident: true, gpu, reason: "old-nvidia" };
    if (support === "unsure") return { build: null, confident: false, gpu, reason: "nvidia-unsure" };
    return { build: "cuda", confident: true, gpu, reason: "nvidia" };
  }
  // Discrete Arc cards have a model letter (A770, B580, Pro A60); Core Ultra's built-in "Arc Graphics" and "Arc 140V" don't
  if (/\bArc(\(TM\))?\s*(Pro\s*)?[AB]\d{2,3}/i.test(gpu)) return { build: "directml", confident: true, gpu, reason: "intel-arc" };
  if (/radeon|\bamd\b|\bati\b/i.test(all)) {
    // Built-in Radeons end in "Graphics" ("Radeon(TM) Graphics", "Radeon 780M Graphics", "Radeon RX Vega 11 Graphics")
    if (!/graphics$/i.test(gpu) && /radeon\s*(\(TM\))?\s*(RX|Pro|R9|R7|HD\s*[78]\d{3})\b/i.test(gpu))
      return { build: "directml", confident: true, gpu, reason: "amd" };
    return { build: "directml", confident: false, gpu, reason: "integrated" };
  }
  if (/intel/i.test(all)) return { build: "directml", confident: false, gpu, reason: "integrated" };
  return none("unknown");
}

/** The line shown at the top of the downloads; empty when there is no recommendation. */
export function recommendationText(reco) {
  if (!reco || !reco.build) return "";
  switch (reco.reason) {
    case "nvidia":
      return `Your graphics card: ${reco.gpu}. Take the CUDA build (it needs NVIDIA driver 580 or newer).`;
    case "amd":
    case "intel-arc":
      return `Your graphics card: ${reco.gpu}. Take the DirectML build: the CUDA build only runs on NVIDIA cards.`;
    case "old-nvidia":
      return `Your graphics card: ${reco.gpu}. The CUDA build runs on GTX 16 and RTX 20 series cards and newer, not on this one, so take the DirectML build.`;
    default:
      return `Your browser is drawing with ${reco.gpu}, which runs the DirectML build. If this PC also has an NVIDIA GTX 16, RTX 20 or newer card, take the CUDA build.`;
  }
}

/** The GPU name and vendor WebGL reports, or null when WebGL is off or blocked. */
export function readGpu() {
  let gl = null;
  try {
    const canvas = document.createElement("canvas");
    // high-performance asks for the discrete GPU on laptops that have one (browsers may still use the integrated one)
    const options = { powerPreference: "high-performance", failIfMajorPerformanceCaveat: false, antialias: false, depth: false };
    gl = canvas.getContext("webgl", options) || canvas.getContext("experimental-webgl", options);
    if (!gl) return null;
    // Firefox puts its (bucketed) name in RENDERER and warns that the debug extension is deprecated
    const ext = /firefox/i.test(navigator.userAgent) ? null : gl.getExtension("WEBGL_debug_renderer_info");
    return {
      renderer: String(gl.getParameter(ext ? ext.UNMASKED_RENDERER_WEBGL : gl.RENDERER) || ""),
      vendor: String(gl.getParameter(ext ? ext.UNMASKED_VENDOR_WEBGL : gl.VENDOR) || ""),
    };
  } catch {
    return null;
  } finally {
    try { gl?.getExtension("WEBGL_lose_context")?.loseContext(); } catch { /* already gone */ }
  }
}

export function platformName() {
  return navigator.userAgentData?.platform || (/Windows/.test(navigator.userAgent) ? "Windows" : "");
}

/** The recommendation for this browser. Only reads the GPU on Windows. */
export function recommendBuild() {
  const platform = platformName();
  if (!/^win/i.test(platform)) return { build: null, confident: false, gpu: "", reason: "not-windows" };
  const gpu = readGpu();
  return gpu ? classifyGpu(gpu.renderer, gpu.vendor, platform) : { build: null, confident: false, gpu: "", reason: "blocked" };
}
