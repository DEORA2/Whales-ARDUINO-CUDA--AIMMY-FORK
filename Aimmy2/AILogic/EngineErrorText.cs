using System;
using System.Text.RegularExpressions;
using Whales2.Other;

namespace Whales2.AILogic
{
    /// <summary>
    /// ONNX Runtime's error texts in plain words for the benchmark table (short: the cell trims long text), and scrubbed of
    /// anything personal (PC name, user name, user folders) before they're saved or logged. ORT's CUDA errors carry the PC
    /// name ("hostname=...") and ORT's own build paths.
    /// </summary>
    internal static class EngineErrorText
    {
        /// <summary>
        /// ONNX Runtime's CUDA provider (1.28 and later) loads cuDNN when a layer first needs it and fails that layer with
        /// "cuDNN is unavailable or disabled for CUDA Execution Provider" when cuDNN is missing or the wrong build.
        /// </summary>
        public static bool CudnnUnavailable(string? text) =>
            text != null && (text.Contains("cuDNN is unavailable", StringComparison.OrdinalIgnoreCase) ||
                             // its cuDNN stand-in's error text, when a cuDNN call comes before the check
                             text.Contains("cuDNN is not available", StringComparison.OrdinalIgnoreCase) ||
                             text.Contains("cuDNN library was not found", StringComparison.OrdinalIgnoreCase));

        /// <summary>A short reason why an engine couldn't run a model. Plain text passes through (scrubbed), so it's safe to
        /// run again on a note that was already explained.</summary>
        public static string Explain(string? raw, string engine)
        {
            string text = raw?.Trim() ?? "";
            if (text.Length == 0) return "no reason given";
            bool trt = engine.Contains("TensorRT", StringComparison.OrdinalIgnoreCase);
            bool Has(params string[] parts)
            {
                foreach (var part in parts)
                    if (text.Contains(part, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }

            if (Has("have not been partitioned to the CUDAExecutionProvider"))
                return "parts of it don't run on CUDA";
            if (Has("no kernel image", "cudaErrorNoKernelImageForDevice", CudaDevices.UnsupportedMarker))
                return "this graphics card isn't supported by the CUDA build (use DirectML)";
            if (Has("no CUDA-capable device", "CUDA failure 100"))
                return "CUDA doesn't see an NVIDIA graphics card";
            if (Has("driver version is insufficient", "CUDA failure 35", "CUDA_ERROR_INSUFFICIENT_DRIVER"))
                return "the NVIDIA driver is too old for CUDA 13";
            if (CudnnUnavailable(text))
                return trt ? "TensorRT couldn't load cuDNN (check the CUDA setup)" : "cuDNN couldn't be loaded (check the CUDA setup)";
            // ONNX Runtime's CUDA call failures carry the library's own error: "CUBLAS failure 3: CUBLAS_STATUS_ALLOC_FAILED"
            var call = Regex.Match(text, @"\b(CUDA|CUBLAS|CUDNN|CUFFT) failure (\d+): ([^;\r\n]+)", RegexOptions.IgnoreCase);
            if (call.Success)
                return $"CUDA couldn't start on this graphics card ({call.Groups[1].Value.ToUpperInvariant()} error {call.Groups[2].Value}: {call.Groups[3].Value.Trim()})";
            if (Has("during capture", "cudaStreamEndCapture", "cudaErrorStreamCapture", "graph capture"))
                return "CUDA graphs couldn't record it";
            if (Has("out of memory", "OUT_OF_MEMORY", "Failed to allocate", "CUDNN_STATUS_ALLOC_FAILED", "cudaErrorMemoryAllocation"))
                return "not enough graphics memory";
            if (Has("LoadLibrary failed", "error 126", "which is missing") || Regex.IsMatch(text, @"\.dll\b.*\bis missing", RegexOptions.IgnoreCase))
                return trt ? "TensorRT's files couldn't be loaded (check the TensorRT setup)"
                           : "CUDA's files couldn't be loaded (check the CUDA setup)";
            if (Has("INVALID_PROTOBUF", "Protobuf parsing failed", "Load model from"))
                return "the model file couldn't be read";
            if (Has("not float32"))
                return "it needs float32 inputs and outputs";
            if (Regex.IsMatch(text, @"model input [\dx]+ does not match", RegexOptions.IgnoreCase))
                return "its input size doesn't fit";
            // Only ORT's own TensorRT errors: "TensorRT isn't set up" and the other plain notes pass through unchanged
            if (trt && Has("[TensorRT EP]", "TensorRT EP", "nvinfer"))
                return "TensorRT couldn't build an engine for it";

            // Unknown: ORT's own first line, scrubbed and kept short
            string line = SessionFactory.ShortError(text);
            line = Regex.Replace(line, @"^\[ErrorCode:\w+\]\s*", "");
            line = Scrub(line);
            return line.Length > 120 ? line[..117].TrimEnd() + "…" : line;
        }

        /// <summary>The text without the PC name (ORT's "hostname=..."), ORT's build paths, or anything the bug report's
        /// redactor hides (user and PC names, user folders).</summary>
        public static string Scrub(string text)
        {
            string s = Regex.Replace(text, @"hostname\s*=\s*[^;\s]*\s*;?\s*", "", RegexOptions.IgnoreCase);
            // ORT's build machine paths (E:\_work\1\s\onnxruntime\core\...\file.cc): keep the file name only
            s = Regex.Replace(s, @"[A-Za-z]:\\(?:a\\)?_work\\[^\s:;""]*\\([^\\\s:;""]+)", "$1");
            s = BugReport.Redact(s);
            return Regex.Replace(s, @"\s+", " ").Trim();
        }
    }
}
