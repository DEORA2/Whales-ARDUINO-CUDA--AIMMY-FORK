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
 * Whether CUDA 12 runs on this NVIDIA card: "ok" (Maxwell and newer), "old" (Kepler, Fermi and older, which CUDA 12
 * dropped), or "unsure" when the name doesn't say (the same name was sold with an old and a newer chip, or there
 * is no model number). Desktop Maxwell starts at the GTX 745/750 and the GTX 900s; mobile Maxwell at the 830M, and
 * the 910M, 920M and 870M/880M are still Kepler. Quadro K620/K1200/K2200 (and K620M/K2200M) are Maxwell.
 */
function nvidiaSupport(name) {
  if (/\bRTX\b/i.test(name)) return "ok";
  if (/\bTITAN\b/i.test(name)) return /\bGTX\s*TITAN\b(?!\s*X)/i.test(name) ? "old" : "ok";
  if (/\bMX\s*\d{3}\b/i.test(name)) return "ok";

  const quadroK = /\bQuadro\s*K(\d{3,4})(M?)\b/i.exec(name);
  if (quadroK) {
    const maxwell = quadroK[2] ? ["620", "2200"] : ["620", "1200", "2200"];
    return maxwell.includes(quadroK[1]) ? "ok" : "old";
  }
  if (/\bQuadro\s*(FX\b|\d)/i.test(name)) return "old";
  const nvs = /\bNVS\s*(\d{3,4})/i.exec(name);
  if (nvs) return nvs[1] === "810" ? "ok" : "old";
  if (/\bTesla\s*([KCS]\d|M\d{4})/i.test(name) || /\bGRID\s*K\d/i.test(name) || /\bION\b/i.test(name)) return "old";
  if (/\b(Quadro|Tesla|GRID)\b/i.test(name)) return "ok";

  const geforce = GEFORCE_NUMBER.exec(name);
  if (!geforce) return /GeForce|\bGTX?\b|\bGTS\b/i.test(name) ? "unsure" : "ok";
  const number = Number(geforce[1]);
  const mobile = (geforce[2] || "").toUpperCase();
  if (number >= 6000) return "old"; // GeForce 6, 7, 8 and 9 series (9800 GT, 8600M GT)
  if (number >= 1000) return "ok"; // GT 1030, GTX 1050 to 1660
  if (number < 700) return "old"; // GeForce 200 to 600, desktop and mobile
  if (number < 800) return !mobile && (number === 745 || number === 750) ? "ok" : "old";
  if (number < 900) {
    if (!mobile) return "unsure";
    if (number <= 825) return "old";
    if (number <= 850) return "ok";
    return number === 860 ? "unsure" : "old"; // the GTX 860M came with Kepler or Maxwell chips
  }
  return (number === 910 || number === 920) && mobile && mobile !== "MX" ? "old" : "ok";
}

/**
 * build: "cuda", "directml" or null (no recommendation). confident: false for integrated GPUs, which may sit next to
 * an NVIDIA card the browser doesn't use, and for NVIDIA cards too old for CUDA 12. An NVIDIA card whose name
 * doesn't tell its generation gets no recommendation rather than a wrong one.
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
    if (support === "old") return { build: "directml", confident: false, gpu, reason: "old-nvidia" };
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
      return `Your graphics card: ${reco.gpu}. Take the CUDA build.`;
    case "amd":
    case "intel-arc":
      return `Your graphics card: ${reco.gpu}. Take the DirectML build: the CUDA build only runs on NVIDIA cards.`;
    case "old-nvidia":
      return `Your graphics card: ${reco.gpu}. CUDA 12 doesn't support cards this old, so try the DirectML build.`;
    default:
      return `Your browser is drawing with ${reco.gpu}, which runs the DirectML build. If this PC also has an NVIDIA card, take the CUDA build.`;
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
