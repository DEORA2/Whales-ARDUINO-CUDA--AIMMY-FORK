using Microsoft.ML.OnnxRuntime;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Whales2.AILogic
{
    /// <summary>
    /// Builds ONNX Runtime sessions the same way for the live model (AIManager) and the benchmark: session options,
    /// CPU threads and the GPU providers, each with the chosen device. Nothing here touches AIManager's status.
    /// </summary>
    internal static class SessionFactory
    {
        /// <summary>
        /// Session options for a GPU engine (default) or for the CPU. On a GPU the model runs there, so ONNX Runtime's
        /// CPU-side memory pools only hold on to RAM and its idle worker threads must sleep. On the CPU the model is
        /// the CPU's work, so it gets ONNX Runtime's own defaults: the memory pool and spinning worker threads.
        /// </summary>
        public static SessionOptions CreateSessionOptions() => CreateSessionOptions(onCpu: false);

        /// <inheritdoc cref="CreateSessionOptions()"/>
        public static SessionOptions CreateSessionOptions(bool onCpu)
        {
            var options = new SessionOptions
            {
                EnableCpuMemArena = onCpu,
                EnableMemoryPattern = false,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            };
            if (!onCpu)
            {
                // ONNX Runtime's CPU worker threads (one per core by default) spin-wait after every run. On CUDA the CPU
                // does almost nothing per run, so with the model running every frame that spinning alone kept ~12 cores
                // busy. Let idle workers sleep instead.
                options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
                options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
            }
            else
            {
                // On the CPU the workers spin inside a run (that is the model's work), but stop as soon as it returns:
                // between runs (the live view's 66 ms pace, a still screen) every core would spin for nothing otherwise
                options.AddSessionConfigEntry("session.force_spinning_stop", "1");
            }
            return options;
        }

        /// <summary>CPU worker threads for a session: a couple on a GPU (only small CPU-side ops), all cores on CPU.</summary>
        public static void SetCpuThreads(SessionOptions options, bool onCpu)
        {
            options.IntraOpNumThreads = onCpu ? 0 : 2; // 0 = ONNX Runtime default (one per physical core)
            options.InterOpNumThreads = 1;
        }

        /// <summary>CUDA provider settings for one device. A new dictionary each time: loads never share or change one.</summary>
        public static Dictionary<string, string> CudaOptions(int deviceId) => new()
        {
            ["device_id"] = deviceId.ToString(),
            // Grow GPU memory only by what is asked for instead of doubling the pool
            ["arena_extend_strategy"] = "kSameAsRequested",
            // Channels-last layout: on an RTX 4080 Laptop this used ~170 MB less RAM and ran
            // slightly faster than the default layout (measured with a 640 YOLO model)
            ["prefer_nhwc"] = "1",
            ["cudnn_conv_algo_search"] = "EXHAUSTIVE",
            ["do_copy_in_default_stream"] = "1",
        };

#if !WHALES_DIRECTML
        public static void AppendCuda(SessionOptions options, int deviceId)
        {
            using var cuda = new OrtCUDAProviderOptions();
            cuda.UpdateOptions(CudaOptions(deviceId));
            options.AppendExecutionProvider_CUDA(cuda);
        }

        /// <summary>
        /// TensorRT first, then CUDA on the same device for any layer TensorRT can't take. Throws when TensorRT can't be
        /// set up (onnxruntime_providers_tensorrt.dll loads only when nvinfer_10.dll and the rest are found).
        /// </summary>
        public static void AppendTensorRtThenCuda(SessionOptions options, Dictionary<string, string> tensorRtOptions, int deviceId)
        {
            using (var trt = new OrtTensorRTProviderOptions())
            {
                trt.UpdateOptions(tensorRtOptions);
                options.AppendExecutionProvider_Tensorrt(trt);
            }
            AppendCuda(options, deviceId);
        }
#endif

        /// <summary>
        /// TensorRT provider settings: FP16, engine and timing caches on disk (the first load builds the engine, later
        /// loads reuse it), and for dynamic models one fixed profile so the engine is built at load, not on the first frame.
        /// </summary>
        public static Dictionary<string, string> TensorRtOptions(int deviceId, string engineCacheDir, string timingCacheDir, string? profileShape)
        {
            var options = new Dictionary<string, string>
            {
                ["device_id"] = deviceId.ToString(),
                ["trt_fp16_enable"] = "1",
                ["trt_engine_cache_enable"] = "1",
                ["trt_engine_cache_path"] = engineCacheDir,
                ["trt_timing_cache_enable"] = "1",
                ["trt_timing_cache_path"] = timingCacheDir,
            };
            if (profileShape != null)
            {
                options["trt_profile_min_shapes"] = profileShape;
                options["trt_profile_opt_shapes"] = profileShape;
                options["trt_profile_max_shapes"] = profileShape;
            }
            return options;
        }

        /// <summary>
        /// "images:1x3x640x640" for a model whose input has a dynamic axis (batch 1, the model's own height and width when
        /// they're fixed, else <paramref name="imageSize"/>). Null when every axis is fixed: TensorRT needs no profile then.
        /// </summary>
        public static string? ProfileShape(string inputName, IReadOnlyList<int> dims, int imageSize)
        {
            if (dims.All(d => d > 0)) return null;
            if (dims.Count != 4) return null;
            int channels = dims[1] > 0 ? dims[1] : 3;
            int height = dims[2] > 0 ? dims[2] : imageSize;
            int width = dims[3] > 0 ? dims[3] : imageSize;
            return $"{inputName}:1x{channels}x{height}x{width}";
        }

        /// <summary>
        /// Folder name for one model's TensorRT engine. ONNX Runtime doesn't notice when a model file, the GPU, TensorRT or
        /// the image size changes under a cached engine, so all of them go into the name and a change builds a new engine.
        /// </summary>
        public static string EngineCacheFolderName(string modelFileName, long modelSize, DateTime modelWriteUtc, int imageSize,
            string gpuName, string tensorRtVersion, string ortVersion)
        {
            string identity = string.Join("|", modelFileName.ToLowerInvariant(), modelSize, modelWriteUtc.Ticks, imageSize,
                gpuName, tensorRtVersion, ortVersion, "fp16");
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..12].ToLowerInvariant();
            string stem = Regex.Replace(Path.GetFileNameWithoutExtension(modelFileName).ToLowerInvariant(), @"[^a-z0-9_.-]", "_");
            if (stem.Length > 40) stem = stem[..40];
            return $"{stem}-{hash}";
        }

        /// <summary>Engine cache folders are named "model-&lt;12 hex&gt;"; only those are ever cleaned up.</summary>
        public static bool IsEngineCacheFolder(string folderName) => Regex.IsMatch(folderName, @"^.+-[0-9a-f]{12}$");

        /// <summary>Which of the cache folders to delete to keep the newest <paramref name="keep"/> (others are left alone).</summary>
        public static List<string> CacheFoldersToPrune(IEnumerable<(string Name, DateTime LastUsedUtc)> folders, int keep) =>
            folders.Where(f => IsEngineCacheFolder(f.Name))
                   .OrderByDescending(f => f.LastUsedUtc)
                   .Skip(Math.Max(0, keep))
                   .Select(f => f.Name)
                   .ToList();

        /// <summary>
        /// ONNX Runtime's error as one readable line: without the source path and error code prefix, and "X is missing"
        /// when a provider DLL couldn't load because a library it needs isn't there.
        /// </summary>
        public static string ShortError(string message)
        {
            string line = message.Split('\n', 2)[0].Trim();
            var missing = Regex.Match(line, "depends on \"([^\"]+)\" which is missing");
            if (missing.Success) return $"{missing.Groups[1].Value} is missing";
            var ort = Regex.Match(line, @"\[ONNXRuntimeError\] : \d+ : \w+ : (.+)$");
            return ort.Success ? ort.Groups[1].Value.Trim() : line;
        }

        /// <summary>The model's first input name and shape, read with a quick CPU session (no optimizations).</summary>
        public static (string Name, int[] Dims) ReadInput(string modelPath)
        {
            using var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL, EnableCpuMemArena = false };
            using var session = new InferenceSession(modelPath, options);
            string name = session.InputNames[0];
            return (name, session.InputMetadata[name].Dimensions.ToArray());
        }
    }
}
