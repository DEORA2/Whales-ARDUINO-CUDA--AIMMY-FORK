using AILogic;
using Whales2.Class;
using Class;
using InputLogic;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Newtonsoft.Json.Linq;
using Other;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using Visuality;
using static AILogic.MathUtil;
using static Other.LogManager;

namespace Whales2.AILogic
{
    internal class AIManager : IDisposable
    {
        #region Variables

        private int _currentImageSize;
        private readonly object _sizeLock = new object();
        private volatile bool _sizeChangePending = false;

        public void RequestSizeChange(int newSize)
        {
            lock (_sizeLock)
            {
                _sizeChangePending = true;
            }
        }

        // Dynamic properties instead of constants
        public int IMAGE_SIZE => _currentImageSize;

        public const int MinScanSize = 160, MaxScanSize = 1024;
        // Scan size: the square captured around the crosshair, resized to the model's input (IMAGE_SIZE). 0 = the
        // model's own size. Set from the UI thread; each frame reads it once, into _frameScan.
        private volatile int _scanSetting;
        // This frame's scan size (only the AI thread uses it): boxes are in these capture pixels, 1:1 with the screen
        private int _frameScan;

        /// <summary>The scan size to use from the next frame on (0: the model's own size). No reload is needed.</summary>
        public void SetScanSize(int size) => _scanSetting = size is >= MinScanSize and <= MaxScanSize ? size : 0;

        /// <summary>A scan size setting's value: 160 to 1024 in steps of 32 (the list's sizes), else 0 (the model's own
        /// size, also for "Same as the model").</summary>
        public static int ParseScanSize(object? value) =>
            int.TryParse(value?.ToString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int size) &&
            size is >= MinScanSize and <= MaxScanSize && size % 32 == 0 ? size : 0;
        private int NUM_DETECTIONS { get; set; } = 8400; // Will be set dynamically for dynamic models
        private bool IsDynamicModel { get; set; } = false;

        // Public static property to check if current loaded model is dynamic
        public static bool CurrentModelIsDynamic { get; private set; } = false;
        private int ModelFixedSize { get; set; } = 640; // Store the fixed size for non-dynamic models
        private int NUM_CLASSES { get; set; } = 1;
        private Dictionary<int, string> _modelClasses = new Dictionary<int, string>
        {
            { 0, "enemy" }
        };
        public Dictionary<int, string> ModelClasses => _modelClasses; // apparently this is better than making _modelClasses public
        public static event Action<Dictionary<int, string>>? ClassesUpdated;
        public static event Action<int>? ImageSizeUpdated;
        public static event Action<bool>? DynamicModelStatusChanged;

        private const int SAVE_FRAME_COOLDOWN_MS = 500;

        private DateTime lastSavedTime = DateTime.MinValue;
        private List<string>? _outputNames;
        private string _inputName = "images";
        // Null until the output shape is known; dynamic-shape models resolve it from
        // the first inference.
        private ModelOutputLayout? _outputLayout;
        private int _metadataClassCount;
        // Trailing per-box values that aren't box/score data: mask coefficients
        // (segment), keypoints (pose) or the rotation angle (obb).
        private int _extraChannels;
        // OBB models end each box with a rotation angle; Ultralytics 8.4+ records whether the head is end-to-end
        private bool _orientedBoxes;
        private bool? _end2endHint;
        // The metadata names the task (detect, pose...). Without it the shape can't tell classes from task values.
        private bool _taskFromMetadata;
        // Frames left in which to look for where a metadata-less model's class scores end (see CheckClassScores)
        private int _scoreChecksLeft;
        private const int ScoreCheckFrames = 30;
        private bool _layoutErrorLogged;
        private RectangleF LastDetectionBox;
        private KalmanPrediction kalmanPrediction;
        private WiseTheFoxPrediction wtfpredictionManager;

        private byte[]? _bitmapBuffer; // Reusable buffer for bitmap operations

        // Display-aware properties
        private int ScreenWidth => DisplayManager.ScreenWidth;
        private int ScreenHeight => DisplayManager.ScreenHeight;
        private int ScreenLeft => DisplayManager.ScreenLeft;
        private int ScreenTop => DisplayManager.ScreenTop;

        private readonly RunOptions? _modeloptions;
        private InferenceSession? _onnxModel;
        // Set when the model runs as a CUDA graph; it owns _onnxModel then
        private CudaGraphRunner? _graphRunner;
        private readonly object _inferenceLock = new();
        private bool _disposed;
        private string _modelName = "";
        /// <summary>The file this load's sessions open (an opset copy, see <see cref="OnnxOpset"/>), and why.</summary>
        private OnnxOpset.SessionModel? _sessionModel;

#if !WHALES_DIRECTML
        // TensorRT for a model with no saved engine yet: CUDA runs the model while a background thread builds the engine,
        // then the AI loop switches to it between two frames (outputs of the old session are in use until the frame ends)
        private sealed record TensorRtPlan(string ModelPath, int Ordinal, CudaDeviceInfo? Device, Whales2.Other.TensorRtCheck Trt,
            string InputName, int[] Dims, int Size, string CacheDir, bool Cached);
        private TensorRtPlan? _tensorRtPlan;
        private volatile InferenceSession? _pendingTensorRt;
        // Set by the switch to TensorRT: the AI loop goes on in a fresh thread
        private bool _handOverLoopThread;
        // One engine build at a time: two at once would compete for the card (and each other's timings)
        private static readonly SemaphoreSlim TensorRtBuildGate = new(1, 1);
#endif
        private static int _tensorRtBuilds;
        // UTC ticks (0 = none), read by the UI thread while the build thread writes them
        private static long _tensorRtBuildingSinceTicks;
        private long _tensorRtWaitStartTicks;

        /// <summary>True while a TensorRT engine is being built in the background (CUDA build; always false in DirectML).</summary>
        public static bool TensorRtBuildRunning => Volatile.Read(ref _tensorRtBuilds) > 0;

        /// <summary>When the TensorRT build running now started (UTC), whichever model it's for (an unloaded model's build
        /// can't be stopped halfway, so it can still be running); null when none is.</summary>
        public static DateTime? TensorRtBuildingSinceUtc => FromTicks(Interlocked.Read(ref _tensorRtBuildingSinceTicks));

        /// <summary>When this model started waiting for its TensorRT engine in the background (UTC); null when it isn't.</summary>
        public DateTime? TensorRtBuildStartedUtc
        {
            get => FromTicks(Interlocked.Read(ref _tensorRtWaitStartTicks));
            private set => Interlocked.Exchange(ref _tensorRtWaitStartTicks, value?.Ticks ?? 0);
        }

        private static DateTime? FromTicks(long ticks) => ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);

        private Thread? _aiLoopThread;
        private volatile bool _isAiLoopRunning;

        // For Auto-Labelling Data System
        private bool PlayerFound = false;

        // Sticky-Aim
        private readonly StickyTargetTracker _stickyTracker = new();

        // Exclusion zones in this frame's capture pixels, and (for the live view) the detections they hid
        private readonly RectangleF[] _captureZones = new RectangleF[ExclusionZones.MaxZones];
        private int _captureZoneCount;
        private readonly List<Prediction> _excludedDetections = new();

        // Idle / searching / tracking / locked, published for the FOV ring and the sidebar whale
        private readonly AimStateTracker _aimStateTracker = new();

        private double CenterXTranslated = 0;
        private double CenterYTranslated = 0;

        // Benchmarking
        private int iterationCount = 0;
        private long totalTime = 0;

        // Status readouts for the UI (read-only, sampled by MainWindow)
        public static string ExecutionProvider { get; private set; } = "N/A";

        /// <summary>Why the last model load couldn't use CUDA (null when it did, or didn't try).</summary>
        public static string? LastCudaError { get; private set; }

        /// <summary>DirectML build: the graphics card the last model load picked (null in the CUDA build or before a load).</summary>
        public static string? DirectMLAdapterName { get; private set; }

        /// <summary>The graphics card the last model load runs on (null on the CPU or before a load).</summary>
        public static string? GpuName { get; private set; }

        /// <summary>That card with the ids the GPU readout matches it by.</summary>
        public static GpuTarget? ActiveGpu { get; private set; }

        /// <summary>Why the model isn't on the chosen engine (e.g. TensorRT fell back to CUDA); null when it is.</summary>
        public static string? EngineNote { get; private set; }

        /// <summary>CUDA build running the last model on the CPU: why, in plain words (null when it's on the GPU).</summary>
        public static string? CpuFallbackReason { get; private set; }

        /// <summary>What kind of problem put the model on the CPU, so the right fix can be offered.</summary>
        public static CpuFallbackKind CpuFallback { get; private set; }

        /// <summary>The model runs on CUDA, but some of its layers run on the CPU every frame (and CUDA graphs can't be used).</summary>
        public static bool PartlyOnCpu { get; private set; }

        /// <summary>What <see cref="PartlyOnCpu"/> means for the user (kept apart from <see cref="EngineNote"/>, which TensorRT rewrites).</summary>
        public static string? PartlyOnCpuNote { get; private set; }

        /// <summary>The last CUDA load got as far as loading the CUDA provider (its DLLs were fine), whatever happened after.</summary>
        public static bool CudaProviderLoaded { get; private set; }

        /// <summary>
        /// ONNX Runtime's CUDA provider tried to load cuDNN in this run and couldn't. It tries only once per run and
        /// remembers the failure, so CUDA can't use cuDNN until Whales restarts, even after it's set up.
        /// </summary>
        public static bool CudnnFailedThisRun { get; private set; }

        /// <summary>"the CUDA 12 build" for a cuDNN folder of another CUDA version's build.</summary>
        internal static string CudnnBuildName(string dir) =>
            Whales2.Other.CudaBuildOfDll.Cudnn(dir) is int major ? $"the CUDA {major} build" : "a build for another CUDA version";

        /// <summary>The cuDNN folder in use when ONNX Runtime couldn't load cuDNN, and when (null: unknown).</summary>
        public static string? CudnnFailedFolder { get; private set; }
        public static DateTime CudnnFailedAtUtc { get; private set; }

        /// <summary>
        /// The cuDNN Whales would use now differs from the one ONNX Runtime failed to load earlier in this run (another
        /// folder, or its files were written since): only then does a restart pick up something new.
        /// </summary>
        public static bool CudnnChangedSinceFailure(Whales2.Other.CudaCheck now)
        {
            if (!CudnnFailedThisRun || !now.Found.TryGetValue("cudnn64_9.dll", out var path)) return false;
            string? dir = System.IO.Path.GetDirectoryName(path);
            if (dir == null) return false;
            if (CudnnFailedFolder == null || !string.Equals(dir, CudnnFailedFolder, StringComparison.OrdinalIgnoreCase)) return true;
            try
            {
                return System.IO.Directory.EnumerateFiles(dir, "cudnn*64_9.dll")
                    .Any(f => System.IO.File.GetLastWriteTimeUtc(f) > CudnnFailedAtUtc);
            }
            catch { return false; }
        }

        /// <summary>How often the live view on Home checks a frame at most (it is paced on purpose).</summary>
        public static double LiveViewTargetFps => 1000.0 / LivePreviewIntervalMs;

        /// <summary>What a load in progress is busy with when it takes long (building a TensorRT engine); null otherwise.</summary>
        public static string? LoadStage { get; private set; }

        private static PerfEngine _lastLoadedEngine;
        private PerfEngine _perfEngine;
        // CUDA device the session runs on (stays 0 in the DirectML build)
        private int _cudaDevice = 0;
        private long _lastInferenceTicks;

        /// <summary>True once the model session started and the inference loop is running.</summary>
        public bool IsRunning => _isAiLoopRunning;

        /// <summary>
        /// Detection frames per second (aiming, tracking, the overlay, auto trigger) over the last second; 0 when idle.
        /// The live view's own runs don't count: it checks a frame every 66 ms on purpose, which read as "15 FPS".
        /// </summary>
        public double CurrentFps => _detectionRate.Current;

        /// <summary>How often the live view on Home checks a frame (about 15 a second by design); 0 when it isn't running.</summary>
        public double CurrentLiveViewFps => _liveViewRate.Current;

        private readonly RateMeter _detectionRate = new(), _liveViewRate = new();

        /// <summary>Frames per second over windows of half a second, written by the AI thread and read by the UI.</summary>
        private sealed class RateMeter
        {
            private int _frames;
            private long _windowStart = Stopwatch.GetTimestamp();
            private long _lastFrame;
            private double _rate;

            public double Current => Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastFrame)).TotalSeconds > 1.5 ? 0 : _rate;

            public void Count()
            {
                long now = Stopwatch.GetTimestamp();
                long last = Interlocked.Exchange(ref _lastFrame, now);

                // After a break (not aiming, live view paused, or a still screen) start a fresh window. Otherwise the
                // first rate after the break is divided by the whole idle time and reads ~0.
                if (last == 0 || Stopwatch.GetElapsedTime(last, now).TotalSeconds > 0.5)
                {
                    _rate = 0;
                    _frames = 0;
                    _windowStart = now;
                    return;
                }

                _frames++;
                double elapsed = Stopwatch.GetElapsedTime(_windowStart, now).TotalSeconds;
                if (elapsed >= 0.5)
                {
                    _rate = _frames / elapsed;
                    _frames = 0;
                    _windowStart = now;
                }
            }
        }

        private void CountFrame(bool previewOnly)
        {
            if (previewOnly) _liveViewRate.Count();
            else _detectionRate.Count();
        }

        private int detectedX { get; set; }
        private int detectedY { get; set; }

        public double AIConf = 0;
        private static int targetX, targetY;

        // Pre-calculated values - now dynamic
        private float _scaleX => ScreenWidth / (float)IMAGE_SIZE;
        private float _scaleY => ScreenHeight / (float)IMAGE_SIZE;

        // Tensor reuse (model inference)
        private DenseTensor<float>? _reusableTensor;
        private List<NamedOnnxValue>? _reusableInputs;

        // What the last capture returned; the loop skips frames where the screen hadn't changed
        private CaptureStatus _lastCaptureStatus = CaptureStatus.NewFrame;

        // True while the current frame only runs for the Home page's live view (not aiming)
        private bool _previewOnlyFrame;
        private long _lastPreviewRun;
        // The live view alone runs the model at most this often (about 15 times a second)
        private const double LivePreviewIntervalMs = 66;

        // Benchmarking
        private readonly Dictionary<string, BenchmarkData> _benchmarks = new();
        private readonly object _benchmarkLock = new();


        private readonly CaptureManager _captureManager = new();
        #endregion Variables

        #region Benchmarking

        private class BenchmarkData
        {
            // All times in Stopwatch ticks, so sub-millisecond steps are measurable
            public long TotalTime { get; set; }
            public int CallCount { get; set; }
            public long MinTime { get; set; } = long.MaxValue;
            public long MaxTime { get; set; }
            public double AverageMs => CallCount > 0 ? TicksToMs(TotalTime) / CallCount : 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private IDisposable Benchmark(string name)
        {
            return new BenchmarkScope(this, name);
        }

        private class BenchmarkScope : IDisposable
        {
            private readonly AIManager _manager;
            private readonly string _name;
            private readonly Stopwatch _sw;

            public BenchmarkScope(AIManager manager, string name)
            {
                _manager = manager;
                _name = name;
                _sw = Stopwatch.StartNew();
            }

            public void Dispose()
            {
                _sw.Stop();
                _manager.RecordBenchmark(_name, _sw.ElapsedTicks);
            }
        }

        private static double TicksToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        private void RecordBenchmark(string name, long elapsedTicks)
        {
            lock (_benchmarkLock)
            {
                if (!_benchmarks.TryGetValue(name, out var data))
                {
                    data = new BenchmarkData();
                    _benchmarks[name] = data;
                }

                data.TotalTime += elapsedTicks;
                data.CallCount++;
                data.MinTime = Math.Min(data.MinTime, elapsedTicks);
                data.MaxTime = Math.Max(data.MaxTime, elapsedTicks);
            }
        }

        public void PrintBenchmarks()
        {
            lock (_benchmarkLock)
            {
                var lines = new List<string>
                {
                    "=== AIManager Performance Benchmarks ==="
                };

                foreach (var kvp in _benchmarks.OrderBy(x => x.Key))
                {
                    var data = kvp.Value;
                    lines.Add($"{kvp.Key}: Avg={data.AverageMs:F3}ms, Min={TicksToMs(data.MinTime):F3}ms, Max={TicksToMs(data.MaxTime):F3}ms, Count={data.CallCount}");
                }

                lines.Add($"Processed frames per busy second: {(totalTime > 0 ? iterationCount * 1000.0 / TicksToMs(totalTime) : 0):F1}, frames: {iterationCount}");

                //File.WriteAllLines("AIManager_Benchmarks.txt", lines);

                Log(LogLevel.Info, string.Join(Environment.NewLine, lines));
            }
        }

        #endregion Benchmarking

        public AIManager(string modelPath)
        {
            // Initialize the cached image size
            _currentImageSize = int.Parse(Dictionary.dropdownState["Image Size"]);
            _scanSetting = Dictionary.dropdownState.TryGetValue("Scan Size", out var scan) ? ParseScanSize((object?)scan) : 0;

            // Initialize DXGI capture for current display
            if (Dictionary.dropdownState["Screen Capture Method"] == "DirectX")
            {
                _captureManager.InitializeDxgiDuplication();
            }

            kalmanPrediction = new KalmanPrediction();
            wtfpredictionManager = new WiseTheFoxPrediction();

            _modeloptions = new RunOptions();

            var sessionOptions = new SessionOptions
            {
                EnableCpuMemArena = true,
                EnableMemoryPattern = false,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                InterOpNumThreads = 1,
                IntraOpNumThreads = 4
            };

            // Load on the GPU (CUDA or DirectML, depending on the build), else the CPU
            Task.Run(() => InitializeModel(sessionOptions, modelPath));
        }

        #region Models

        private async Task InitializeModel(SessionOptions sessionOptions, string modelPath)
        {
            using (Benchmark("ModelInitialization"))
            {
                // LoadModelAsync reports its own failures, and already falls back to the CPU when the GPU can't run the model
                try
                {
                    await LoadModelAsync(modelPath);
                }
                catch (Exception ex)
                {
                    Log(LogLevel.Error, $"Error starting the model: {ex.Message}", true);
                }

                FileManager.CurrentlyLoadingModel = false;
            }
        }

        /// <summary>
        /// Creates the session on the best engine there is: DirectML in the DirectML build; in the CUDA build TensorRT when
        /// chosen and set up (falling back to CUDA with the reason in <see cref="EngineNote"/>), else CUDA; the CPU last.
        /// Uses the chosen graphics card, found again by its saved key at every load.
        /// </summary>
        private InferenceSession CreateSession(string modelPath, HashSet<string> available, out string provider)
        {
#if WHALES_DIRECTML
            provider = "CPU";
            // DirectML build: the chosen (or high-performance) graphics card through DirectX 12, CPU as last resort.
            if (available.Contains("DmlExecutionProvider"))
            {
                using var dmlOptions = SessionFactory.CreateSessionOptions();
                bool appended = false;
                try
                {
                    var adapter = DirectMLAdapter.Pick(Whales2.Other.EngineSettings.GpuKey);
                    dmlOptions.AppendExecutionProvider_DML(adapter.DeviceId);
                    DirectMLAdapterName = adapter.Name;
                    GpuName = adapter.Name;
                    ActiveGpu = adapter.Adapter is { } info ? GpuTarget.From(info) : null;
                    Log(LogLevel.Info, $"DirectML on {adapter.Name} (device {adapter.DeviceId})");
                    appended = true;
                }
                catch (Exception ex)
                {
                    Log(LogLevel.Warning, $"DirectML failed, falling back to CPU: {ex.Message}", true, 6000);
                }
                if (appended)
                {
                    SessionFactory.SetCpuThreads(dmlOptions, onCpu: false);
                    var session = new InferenceSession(modelPath, dmlOptions);
                    provider = "DirectML";
                    return session;
                }
            }
            // The CPU runs the model itself: CPU-tuned options (memory pool, spinning inside a run)
            using var cpuSessionOptions = SessionFactory.CreateSessionOptions(onCpu: true);
            cpuSessionOptions.AppendExecutionProvider_CPU();
            SessionFactory.SetCpuThreads(cpuSessionOptions, onCpu: true);
            return new InferenceSession(modelPath, cpuSessionOptions);
#else
            var (ordinal, device) = CudaDevices.Resolve(Whales2.Other.EngineSettings.GpuKey);
            bool cuda = available.Contains("CUDAExecutionProvider");
            // A card this CUDA build has no code for fails inside ONNX Runtime (at load, or on every frame), even though
            // CUDA itself starts. With no card chosen, take a supported one if the PC has one; else run on the CPU and say why.
            if (cuda && CudaDevices.TooOldForCuda(device) is { } tooOld)
            {
                var supported = CudaDevices.FirstSupported();
                if (supported != null && string.IsNullOrEmpty(Whales2.Other.EngineSettings.GpuKey))
                {
                    Log(LogLevel.Info, $"{tooOld} Using {supported.Name} instead.");
                    (ordinal, device) = (supported.Ordinal, supported);
                }
                else
                {
                    cuda = false;
                    LastCudaError = supported != null
                        ? $"{tooOld} {supported.Name} in this PC is supported: pick it as the graphics card on the Performance page."
                        : tooOld;
                    Log(LogLevel.Warning, LastCudaError);
                }
            }
            _cudaDevice = ordinal;

            // ONNX Runtime loads cuDNN when a layer first needs it, tries only once per run and remembers a failure: never
            // let it try while Whales hasn't found a CUDA 13 cuDNN (which it preloads), or setting CUDA up later in this
            // run couldn't take effect without a restart
            if (cuda)
            {
                Whales2.Other.CudaCheck? setup = null;
                try { setup = Whales2.Other.CudaSetup.Check(); } catch { }
                if (setup != null && setup.Missing.Any(d => Whales2.Other.CudaSetup.CudnnDlls.Contains(d, StringComparer.OrdinalIgnoreCase)))
                {
                    cuda = false;
                    LastCudaError = "cuDNN 9 for CUDA 13 isn't set up on this PC.";
                    Log(LogLevel.Warning, $"CUDA wasn't tried: {LastCudaError}");
                }
            }

            if (cuda && Whales2.Other.EngineSettings.UseTensorRt)
            {
                var plan = PlanTensorRt(modelPath, available, ordinal, device);
                // A saved engine loads in seconds, but not while TensorRT builds another one (it waits for that build to end)
                if (plan is { Cached: true } && TensorRtBuildGate.Wait(0))
                {
                    InferenceSession? trtSession;
                    string? failure;
                    try { trtSession = TryCreateTensorRtSession(plan, background: false, out failure); }
                    finally { TensorRtBuildGate.Release(); }
                    if (trtSession != null)
                    {
                        provider = "TensorRT";
                        UseGpu(device);
                        return trtSession;
                    }
                    EngineNote = failure;
                    Log(LogLevel.Warning, failure ?? "TensorRT didn't start, so CUDA runs the model.", true, 8000);
                }
                else if (plan != null)
                {
                    // No saved engine yet, or TensorRT is busy building another model's: CUDA runs this one until TensorRT
                    // can take it, in the background (started by LoadModelAsync)
                    _tensorRtPlan = plan;
                }
            }

            // CUDA (needs the NVIDIA CUDA 13 + cuDNN 9 runtime), then the CPU. MainWindow tells the user when it's the
            // CPU (about 30 times slower) and offers the fix, so these logs carry ONNX Runtime's full text only.
            if (cuda)
            {
                SessionOptions? cudaOptions = SessionFactory.CreateSessionOptions();
                try
                {
                    SessionFactory.AppendCuda(cudaOptions, ordinal);
                    CudaProviderLoaded = true;
                }
                catch (Exception ex)
                {
                    // The provider couldn't load: a CUDA / cuDNN DLL is missing or the wrong version, or no GPU
                    cudaOptions.Dispose();
                    cudaOptions = null;
                    LastCudaError = ex.Message;
                    SafeLog(LogLevel.Warning, $"CUDA couldn't be used, so the CPU runs the model: {ex.Message}");
                }

                if (cudaOptions != null)
                {
                    InferenceSession? session = null;
                    using (cudaOptions)
                    {
                        SessionFactory.SetCpuThreads(cudaOptions, onCpu: false);
                        try
                        {
                            session = new InferenceSession(modelPath, cudaOptions);
                            // One run now: a card ONNX Runtime has no code for, or a cuDNN that only fails once a layer
                            // runs, would otherwise load fine and then fail on every frame
                            ProbeRun(session);
                        }
                        catch (Exception ex)
                        {
                            // CUDA loaded but couldn't run this model (card, driver, graphics memory): the CPU still can,
                            // instead of leaving no model at all
                            session?.Dispose();
                            session = null;
                            LastCudaError = ex.Message;
                            // ONNX Runtime 1.32 loads cuDNN only when a layer first needs it: a missing or wrong cuDNN shows
                            // up here, not when the provider loads. That's a files problem, so the CUDA setup can fix it.
                            if (EngineErrorText.CudnnUnavailable(ex.Message))
                            {
                                CudaProviderLoaded = false;
                                CudnnFailedThisRun = true;
                                CudnnFailedAtUtc = DateTime.UtcNow;
                                try
                                {
                                    CudnnFailedFolder = Whales2.Other.CudaSetup.Check().Found.TryGetValue("cudnn64_9.dll", out var cudnn)
                                        ? System.IO.Path.GetDirectoryName(cudnn) : null;
                                }
                                catch { CudnnFailedFolder = null; }
                            }
                            SafeLog(LogLevel.Warning, $"CUDA couldn't start the model, so the CPU runs it: {ex.Message}");
                        }
                    }
                    if (session != null)
                    {
                        provider = "CUDA";
                        UseGpu(device);
                        SafeLog(LogLevel.Info, $"CUDA on {device?.Name ?? "the default GPU"} (device {ordinal})");
                        return session;
                    }
                }
            }

            // Notes about TensorRT handing over to CUDA don't apply any more: neither runs this model
            EngineNote = null;
            _tensorRtPlan = null;
            provider = "CPU";
            using var cpuOptions = SessionFactory.CreateSessionOptions(onCpu: true);
            cpuOptions.AppendExecutionProvider_CPU();
            SessionFactory.SetCpuThreads(cpuOptions, onCpu: true);
            return new InferenceSession(modelPath, cpuOptions);
#endif
        }

#if !WHALES_DIRECTML
        /// <summary>Logging must never decide the engine: a log write that fails (debug.txt busy) is ignored here.</summary>
        private static void SafeLog(LogLevel level, string message)
        {
            try { Log(level, message); } catch { }
        }

        /// <summary>
        /// Runs the model once on zeros (float inputs only; other input types are left to the first frame). Throws what
        /// ONNX Runtime throws, e.g. "no kernel image is available" on a card the provider has no code for.
        /// </summary>
        private void ProbeRun(InferenceSession session)
        {
            string name = session.InputNames[0];
            var meta = session.InputMetadata[name];
            if (meta.ElementType != typeof(float)) return;
            int[] dims = meta.Dimensions.ToArray();
            if (dims.Length != 4) return;
            int[] shape =
            {
                1,
                dims[1] > 0 ? dims[1] : 3,
                dims[2] > 0 ? dims[2] : IMAGE_SIZE,
                dims[3] > 0 ? dims[3] : IMAGE_SIZE,
            };
            var zeros = new DenseTensor<float>(shape);
            using var _ = session.Run(new[] { NamedOnnxValue.CreateFromTensor(name, zeros) }, new[] { session.OutputNames[0] });
        }

        /// <summary>
        /// Why the CUDA build ended up on the CPU, in words a user can act on, and what kind of fix fits: switching to the
        /// DirectML build (no NVIDIA card, or one too old), the driver, setting up CUDA, or the error itself.
        /// </summary>
        private static (CpuFallbackKind Kind, string Reason) DescribeCpuFallback(bool hasCudaProvider)
        {
            Whales2.Other.CudaCheck? check = null;
            try { check = Whales2.Other.CudaSetup.Check(); } catch { }

            if (check?.State == Whales2.Other.CudaState.NoNvidiaGpu)
                return (CpuFallbackKind.NoNvidiaGpu, "This PC has no NVIDIA graphics card, and the CUDA build needs one. " +
                    "The DirectML build runs the model on your graphics card, with nothing to install.");
            if (LastCudaError is { } own && own.Contains(CudaDevices.UnsupportedMarker, StringComparison.Ordinal))
                return (CpuFallbackKind.GpuTooOld, own);
            if (LastCudaError is { } kernel && (kernel.Contains("no kernel image", StringComparison.OrdinalIgnoreCase) ||
                                                kernel.Contains("cudaErrorNoKernelImageForDevice", StringComparison.OrdinalIgnoreCase)))
                return (CpuFallbackKind.GpuTooOld, $"{GpuName ?? "This graphics card"} {CudaDevices.UnsupportedMarker}, which runs on GTX 16 " +
                    "and RTX 20 series and newer gaming cards. The DirectML build runs on it.");
            if (check?.State == Whales2.Other.CudaState.DriverTooOld)
                return (CpuFallbackKind.Driver, $"Your NVIDIA driver ({check.DriverVersion}) is too old for CUDA 13 (it needs {Whales2.Other.CudaSetup.MinDriver:0} or newer).");
            if (check?.State == Whales2.Other.CudaState.NoDriver)
                return (CpuFallbackKind.Driver, "Your NVIDIA card's driver isn't installed, so CUDA can't run.");
            if (check?.State == Whales2.Other.CudaState.Missing)
            {
                string missing = string.Join(", ", check.Missing.Take(3)) + (check.Missing.Count > 3 ? ", …" : "");
                string wrongBuild = check.WrongBuildCudnnDirs.Count > 0
                    ? $" The cuDNN 9 found on this PC is {CudnnBuildName(check.WrongBuildCudnnDirs[0])}, which this version can't use."
                    : "";
                return (CpuFallbackKind.CudaNotSetUp, $"CUDA 13 and cuDNN 9 aren't set up on this PC ({missing} missing).{wrongBuild}");
            }
            if (!hasCudaProvider)
                return (CpuFallbackKind.CudaFailed, "This copy of ONNX Runtime has no CUDA provider.");
            return (CpuFallbackKind.CudaFailed, $"CUDA didn't start: {EngineErrorText.Explain(LastCudaError, "CUDA").TrimEnd('.', '…')}.");
        }
#endif

        private static void UseGpu(CudaDeviceInfo? device)
        {
            GpuName = device?.Name;
            ActiveGpu = device != null ? GpuTarget.From(device) : null;
        }

#if !WHALES_DIRECTML
        /// <summary>
        /// Whether TensorRT can run this model, and where its engine is cached (per model, size, card and TensorRT version).
        /// Null (with the reason in <see cref="EngineNote"/>) when it can't: the caller uses CUDA then.
        /// </summary>
        private TensorRtPlan? PlanTensorRt(string modelPath, HashSet<string> available, int ordinal, CudaDeviceInfo? device)
        {
            if (!available.Contains("TensorrtExecutionProvider"))
            {
                EngineNote = "This copy of ONNX Runtime has no TensorRT provider, so CUDA runs the model.";
                Log(LogLevel.Warning, EngineNote, true, 6000);
                return null;
            }
            var trt = Whales2.Other.TensorRtSetup.Check();
            if (!trt.Ready)
            {
                EngineNote = "TensorRT isn't set up, so CUDA runs the model. Set it up on the Performance page.";
                Log(LogLevel.Warning, $"{EngineNote} ({trt.Problem})", true, 6000);
                return null;
            }

            try
            {
                var (inputName, dims) = SessionFactory.ReadInput(modelPath);
                int size = dims.Length == 4 && dims[2] > 0 ? dims[2] : IMAGE_SIZE;
                // Keyed on the model as exported (an opset copy made again keeps its engine), tagged when it runs as a copy
                var (file, tag) = _sessionModel is { } source && string.Equals(source.Path, modelPath, StringComparison.OrdinalIgnoreCase)
                    ? source.EngineCacheKey
                    : (new FileInfo(modelPath), "");
                string cache = Path.Combine(Whales2.Other.TensorRtSetup.CacheRoot, SessionFactory.EngineCacheFolderName(
                    file.Name, file.Length, file.LastWriteTimeUtc, size, device?.Name ?? $"cuda{ordinal}", trt.CacheId, (ModelBenchmark.OrtVersion() ?? "") + tag));
                Directory.CreateDirectory(cache);
                return new TensorRtPlan(modelPath, ordinal, device, trt, inputName, dims, size, cache,
                    Whales2.Other.TensorRtSetup.HasEngine(cache));
            }
            catch (Exception ex)
            {
                EngineNote = $"TensorRT didn't start, so CUDA runs the model: {SessionFactory.ShortError(ex.Message)}";
                Log(LogLevel.Warning, EngineNote, true, 8000);
                return null;
            }
        }

        /// <summary>
        /// TensorRT (FP16) with CUDA behind it for layers TensorRT can't take. Without a saved engine this builds one, which
        /// takes minutes; with one it loads in seconds. Null with the reason in <paramref name="failure"/> when it can't run.
        /// <paramref name="background"/>: built while CUDA already runs the model, so the load readout isn't touched.
        /// </summary>
        private InferenceSession? TryCreateTensorRtSession(TensorRtPlan plan, bool background, out string? failure)
        {
            failure = null;
            try
            {
                var problems = Whales2.Other.TensorRtSetup.PrepareForSession(plan.Trt);
                if (problems.Count > 0) Log(LogLevel.Warning, $"TensorRT DLLs: {string.Join("; ", problems)}");

                if (!background) LoadStage = plan.Cached ? "Loading TensorRT" : "Optimizing for TensorRT (first load only)";

                using var options = SessionFactory.CreateSessionOptions();
                SessionFactory.SetCpuThreads(options, onCpu: false);
                SessionFactory.AppendTensorRtThenCuda(options,
                    SessionFactory.TensorRtOptions(plan.Ordinal, plan.CacheDir, ModelBenchmark.TimingCacheFolder(plan.Trt),
                        SessionFactory.ProfileShape(plan.InputName, plan.Dims, plan.Size)),
                    plan.Ordinal);
                var session = new InferenceSession(plan.ModelPath, options);
                try
                {
                    // One run now, so nothing is left to build on the first aiming frame
                    var probe = new DenseTensor<float>(new[] { 1, plan.Dims.Length == 4 && plan.Dims[1] > 0 ? plan.Dims[1] : 3, plan.Size, plan.Size });
                    using var _ = session.Run(new[] { NamedOnnxValue.CreateFromTensor(plan.InputName, probe) }, new[] { session.OutputNames[0] });
                }
                catch
                {
                    session.Dispose();
                    throw;
                }

                try { Directory.SetLastWriteTimeUtc(plan.CacheDir, DateTime.UtcNow); } catch { }
                Whales2.Other.TensorRtSetup.PruneEngineCache();
                // Debug mode's log file can be busy with another thread's line: that mustn't throw the session away
                try { Log(LogLevel.Info, $"TensorRT {plan.Trt.VersionText} (FP16) on {plan.Device?.Name ?? "the default GPU"} (device {plan.Ordinal}), engine cache {plan.CacheDir}"); }
                catch { }
                return session;
            }
            catch (Exception ex)
            {
                failure = $"TensorRT didn't start, so CUDA runs the model: {SessionFactory.ShortError(ex.Message)}";
                return null;
            }
            finally
            {
                if (!background) LoadStage = null;
            }
        }

        /// <summary>
        /// Builds the TensorRT engine on its own thread while CUDA runs the model; the AI loop switches to it when it's ready.
        /// A thread of its own (not the pool) so ONNX Runtime's per-thread state for the build goes when it ends.
        /// </summary>
        private void StartTensorRtInBackground(TensorRtPlan plan)
        {
            TensorRtBuildStartedUtc = DateTime.UtcNow;
            EngineNote = plan.Cached
                ? "TensorRT is still optimizing another model, so CUDA runs this one until it's done. Then Whales switches to TensorRT by itself."
                : "Optimizing the model for TensorRT in the background (only its first load does this, usually a few minutes). " +
                  "CUDA runs it until then, and Whales switches to TensorRT by itself.";
            new Thread(() => BuildTensorRtInBackground(plan))
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "Whales TensorRT build",
            }.Start();

            // The AI loop runs already: an exception from here would make InitializeModel load the model a second time
            try
            {
                Log(LogLevel.Info, plan.Cached
                    ? $"TensorRT is busy optimizing another model, so CUDA runs {_modelName} until it's done. Then Whales switches to TensorRT by itself."
                    : $"Optimizing {_modelName} for TensorRT in the background. CUDA runs it meanwhile, and Whales switches " +
                      "to TensorRT by itself when it's ready (first load only, a few minutes).", true, 8000);
            }
            catch { }
        }

        private void BuildTensorRtInBackground(TensorRtPlan plan)
        {
            bool entered = false;
            try
            {
                TensorRtBuildGate.Wait();
                entered = true;
                // Unloaded, or switched to CUDA, while an earlier build held the gate
                if (_disposed || !Whales2.Other.EngineSettings.UseTensorRt) return;

                InferenceSession? session;
                string? failure;
                Interlocked.Increment(ref _tensorRtBuilds);
                Interlocked.Exchange(ref _tensorRtBuildingSinceTicks, DateTime.UtcNow.Ticks);
                try
                {
                    // An earlier load of this model may have saved the engine while this one waited
                    bool cached = Whales2.Other.TensorRtSetup.HasEngine(plan.CacheDir);
                    session = TryCreateTensorRtSession(plan with { Cached = cached }, background: true, out failure);

                    // A session that built its engine keeps TensorRT's builder memory, and TensorRT only lets it go once
                    // none of its objects is left (about 2.3 GB more than the same engine loaded from the cache, on an
                    // RTX 4080 laptop). So close the session that built it first, then load the saved engine fresh.
                    if (session != null && !cached && Whales2.Other.TensorRtSetup.HasEngine(plan.CacheDir))
                    {
                        session.Dispose();
                        session = _disposed ? null : TryCreateTensorRtSession(plan with { Cached = true }, background: true, out failure);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _tensorRtBuildingSinceTicks, 0);
                    Interlocked.Decrement(ref _tensorRtBuilds);
                }

                if (session != null)
                {
                    lock (_inferenceLock)
                    {
                        if (!_disposed)
                        {
                            _pendingTensorRt = session;
                            session = null;
                        }
                    }
                    // This model was unloaded meanwhile: the engine stays saved, so its next load starts on TensorRT
                    session?.Dispose();
                    return;
                }
                if (!_disposed) TensorRtBuildFailed(failure ?? "TensorRT didn't start, so CUDA runs the model.");
            }
            catch (Exception ex)
            {
                if (!_disposed) TensorRtBuildFailed($"TensorRT didn't start, so CUDA runs the model: {SessionFactory.ShortError(ex.Message)}");
            }
            finally
            {
                if (entered) TensorRtBuildGate.Release();
            }
        }

        private void TensorRtBuildFailed(string note)
        {
            TensorRtBuildStartedUtc = null;
            EngineNote = note;
            // This thread ends here: a notice that can't be shown (Whales closing) mustn't take the app down with it
            try { Log(LogLevel.Warning, note, true, 8000); } catch { }
        }

        /// <summary>
        /// Binds the TensorRT session to fixed GPU buffers (no CUDA graph: TensorRT runs its own engine), so the GPU capture
        /// can hand it the picture in graphics memory and the CPU path copies from page-locked memory. The runner owns the
        /// session then. When it can't, TensorRT keeps running from CPU buffers as before.
        /// </summary>
        private void BindTensorRtToGpu()
        {
            if (_onnxModel == null || _graphRunner != null) return;
            var runner = CudaGraphRunner.ForSession(_onnxModel, IMAGE_SIZE, _cudaDevice, out var reason);
            if (runner == null)
            {
                Log(LogLevel.Info, $"TensorRT runs from CPU buffers: {reason}");
                return;
            }
            _graphRunner = runner;
            Log(LogLevel.Info, "TensorRT runs from GPU buffers");
        }

        /// <summary>
        /// On the AI loop thread, between frames: the TensorRT session replaces the CUDA one (or CUDA graph). Only here is no
        /// output of the old session still in use (graph outputs and results are read after the inference lock is let go).
        /// </summary>
        private void SwitchToTensorRt()
        {
            lock (_inferenceLock)
            {
                var session = _pendingTensorRt;
                _pendingTensorRt = null;
                if (session == null) return;
                if (_disposed)
                {
                    session.Dispose();
                    return;
                }
                if (_graphRunner != null)
                {
                    _graphRunner.Dispose();   // also disposes its session (_onnxModel)
                    _graphRunner = null;
                }
                else
                {
                    _onnxModel?.Dispose();
                }
                _onnxModel = session;
                BindTensorRtToGpu();
            }

            _handOverLoopThread = true;
            TensorRtBuildStartedUtc = null;
            ExecutionProvider = "TensorRT";
            EngineNote = null;
            // TensorRT built its own engine for the whole model: the CUDA partitioning that put layers on the CPU is gone
            PartlyOnCpu = false;
            PartlyOnCpuNote = null;
            _perfEngine = PerfHistory.EngineOf("TensorRT", false);
            PerfHistory.Mark($"Engine changed to {PerfHistory.EngineName(_perfEngine)} ({_modelName})");
            _lastLoadedEngine = _perfEngine;
            try { Log(LogLevel.Info, "TensorRT is ready, so the model runs on it now. Later loads of this model start on TensorRT straight away.", true, 6000); }
            catch { }
            ShowProviderNotice("USING TENSORRT");
        }
#endif

        /// <summary>
        /// Swaps the CUDA session for a CUDA graph runner when the model allows it (all layers on CUDA,
        /// float input/output). The normal session stays in use otherwise.
        /// </summary>
        private void TryEnableCudaGraph(string modelPath)
        {
            var runner = CudaGraphRunner.TryCreate(modelPath, IMAGE_SIZE, SessionFactory.CudaOptions(_cudaDevice),
                SessionFactory.CreateSessionOptions, out var reason, _cudaDevice);
            if (runner == null)
            {
                Log(LogLevel.Info, $"CUDA graphs not used for this model, running normal CUDA: {reason}");
                // ONNX Runtime refuses CUDA graphs when it put some layers on the CPU: those run there every frame, with
                // copies back and forth, so the model is slower than its size says (some community exports do this)
                if (reason != null && reason.Contains("have not been partitioned to the CUDAExecutionProvider", StringComparison.OrdinalIgnoreCase))
                {
                    PartlyOnCpu = true;
                    // Re-exporting only helps a model newer than opset 21 that Whales couldn't run as opset 21 itself
                    string advice = _sessionModel is { Blocked: { } blocked, Opset: > OnnxOpset.GpuOpset } exported
                        ? $"It's exported at ONNX opset {exported.Opset}, and ONNX Runtime has no CUDA code yet for some layers newer " +
                          $"than opset {OnnxOpset.GpuOpset}. Whales can't run it as opset {OnnxOpset.GpuOpset} itself ({blocked}), so " +
                          $"exporting it again at opset {OnnxOpset.GpuOpset} or lower usually fixes it; the DirectML build may also run it faster."
                        : "The DirectML build may run it faster.";
                    PartlyOnCpuNote = "Some of this model's layers can't run on CUDA, so they run on the CPU every frame and CUDA graphs " +
                                 $"can't be used: expect lower FPS than its size suggests. {advice}";
                    Log(LogLevel.Warning, $"{_modelName} runs partly on the CPU: {PartlyOnCpuNote}");
                    ShowProviderNotice("USING CUDA (PARTLY CPU)");
                    return;
                }
                ShowProviderNotice("USING CUDA");
                return;
            }

            _onnxModel?.Dispose();
            _onnxModel = runner.Session;
            _graphRunner = runner;
            Log(LogLevel.Info, $"CUDA graphs on ({IMAGE_SIZE}x{IMAGE_SIZE})");
            ShowProviderNotice("USING CUDA GRAPHS");
        }

        /// <summary>
        /// CUDA graphs, unless a TensorRT build is running: ONNX Runtime records the graph in CUDA's global capture mode,
        /// which a build's memory calls on another thread would break (or the build would fail). A model that then
        /// switches to TensorRT loses nothing; one staying on CUDA gets its graph at its next load.
        /// </summary>
        private void EnableCudaGraphUnlessBuilding(string modelPath)
        {
#if WHALES_DIRECTML
            TryEnableCudaGraph(modelPath);
#else
            if (!TensorRtBuildGate.Wait(0))
            {
                Log(LogLevel.Info, "CUDA graphs not used for this load: TensorRT is building an engine in the background");
                ShowProviderNotice("USING CUDA");
                return;
            }
            try { TryEnableCudaGraph(modelPath); }
            finally { TensorRtBuildGate.Release(); }
#endif
        }

        private static void ShowProviderNotice(string message)
        {
            try
            {
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    try { new NoticeBar(message, 2000).Show(); } catch { }
                });
            }
            catch { }
        }

        private Task LoadModelAsync(string modelPath)
        {
            string provider = "CPU";
            _modelName = Path.GetFileNameWithoutExtension(modelPath);
            ExecutionProvider = "N/A";
            LastCudaError = null;
            EngineNote = null;
            CpuFallbackReason = null;
            CpuFallback = CpuFallbackKind.None;
            PartlyOnCpu = false;
            PartlyOnCpuNote = null;
            CudaProviderLoaded = false;
            GpuName = null;
            ActiveGpu = null;

#if !WHALES_DIRECTML
            // Load the chosen CUDA / cuDNN DLLs by full path first, so ONNX Runtime gets one matching set
            try
            {
                var problems = Whales2.Other.CudaSetup.PrepareForSession();
                if (problems.Count > 0) Log(LogLevel.Warning, $"CUDA DLLs: {string.Join("; ", problems)}");
            }
            catch (Exception ex)
            {
                Log(LogLevel.Warning, $"CUDA DLLs couldn't be prepared: {ex.Message}");
            }
#endif

            // Only providers the loaded native onnxruntime.dll actually exports.
            // Trying to append an EP the build doesn't include throws
            // EntryPointNotFoundException, so gate every try on this set.
            var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var ep in OrtEnv.Instance().GetAvailableProviders())
                    available.Add(ep);
            }
            catch { /* empty set => we fall through to CPU */ }

            // A model exported at opset 22-24 runs from an opset 21 copy when its layers are the same there: ONNX Runtime
            // has no GPU code yet for some of the newer layer versions, and runs those on the CPU
            var sessionModel = _sessionModel = OnnxOpset.ForSession(modelPath);
            if (sessionModel.Note != null)
            {
                try { Log(sessionModel.Relabelled ? LogLevel.Info : LogLevel.Warning, sessionModel.Note); } catch { }
            }
            string sessionPath = sessionModel.Path;

            try
            {
                try
                {
                    _onnxModel = CreateSession(sessionPath, available, out provider);
                }
                catch (Exception copyFailed) when (sessionModel.Relabelled && OnnxOpset.Classify(copyFailed) != OnnxOpset.CopyFailure.Unrelated)
                {
                    // Something the check can't see (a layer given a number type opset 21 doesn't have), or the copy's
                    // file went missing: the model as exported may still load. Only a graph error that the model as
                    // exported doesn't have sets the copy aside for later loads; a device error (graphics memory, a
                    // driver reset) isn't caught here at all, since it isn't the copy's fault.
                    try { Log(LogLevel.Warning, $"{_modelName}'s opset {OnnxOpset.GpuOpset} copy didn't load, so it runs as exported: {copyFailed.Message}"); } catch { }
                    sessionModel = _sessionModel = sessionModel with
                    {
                        Path = modelPath, Relabelled = false, Blocked = $"its opset {OnnxOpset.GpuOpset} copy didn't load",
                    };
                    sessionPath = modelPath;
                    provider = "CPU";
                    LastCudaError = null;
                    EngineNote = null;
                    CudaProviderLoaded = false;
#if !WHALES_DIRECTML
                    _tensorRtPlan = null;
#endif
                    _onnxModel = CreateSession(sessionPath, available, out provider);
                    if (OnnxOpset.Classify(copyFailed) == OnnxOpset.CopyFailure.Graph)
                        OnnxOpset.Reject(modelPath, copyFailed.Message);
                }
                if (_disposed)
                {
                    // This manager was replaced while the session was being created: don't keep it running
                    _onnxModel.Dispose();
                    _onnxModel = null;
                    return Task.CompletedTask;
                }
                ExecutionProvider = provider; // only report a provider once the session actually started

                // Validate the onnx model output shape (ensure model is OnnxV8)
                if (!ValidateOnnxShape())
                {
                    ExecutionProvider = "N/A";
                    _onnxModel?.Dispose();
                    return Task.CompletedTask;
                }

#if !WHALES_DIRECTML
                if (provider == "CPU")
                {
                    var (kind, reason) = DescribeCpuFallback(available.Contains("CUDAExecutionProvider"));
                    CpuFallbackReason = reason;
                    CpuFallback = kind;   // set last: MainWindow reads the reason once it sees the kind
                    Log(LogLevel.Warning, $"The model runs on the CPU: {reason}");
                }
#endif
                if (provider == "CUDA")
                    EnableCudaGraphUnlessBuilding(sessionPath);
                else
                {
#if !WHALES_DIRECTML
                    // Under the inference lock, like the TensorRT swap: Dispose can't free the session while it's being bound
                    if (provider == "TensorRT")
                        lock (_inferenceLock)
                        {
                            if (!_disposed) BindTensorRtToGpu();
                        }
#endif
                    ShowProviderNotice(provider switch { "DirectML" => "USING DIRECTML", "TensorRT" => "USING TENSORRT", _ => "USING CPU" });
                }

                _perfEngine = PerfHistory.EngineOf(provider, _graphRunner != null);
                string engineName = PerfHistory.EngineName(_perfEngine);
                string modelName = Path.GetFileNameWithoutExtension(modelPath);
                PerfHistory.Mark(_lastLoadedEngine != PerfEngine.None && _lastLoadedEngine != _perfEngine
                    ? $"Engine changed to {engineName} ({modelName})"
                    : $"Loaded {modelName} on {engineName}");
                _lastLoadedEngine = _perfEngine;

                // Pre-allocate bitmap buffer
                _bitmapBuffer = new byte[3 * IMAGE_SIZE * IMAGE_SIZE];
            }
            catch (Exception ex)
            {
                if (provider is "CUDA" or "TensorRT") LastCudaError = ex.Message;
                Log(LogLevel.Error, $"Error loading the model: {ex.Message}", true);
                _onnxModel?.Dispose();
                return Task.CompletedTask;
            }

            if (_disposed) return Task.CompletedTask;

            // Begin the loop
            _isAiLoopRunning = true;
            StartAiLoopThread();

#if !WHALES_DIRECTML
            if (_tensorRtPlan is { } plan && provider == "CUDA")
                StartTensorRtInBackground(plan);
#endif
            return Task.CompletedTask;
        }

        private bool ValidateOnnxShape()
        {
            if (_onnxModel != null)
            {
                var inputMetadata = _onnxModel.InputMetadata;
                var outputMetadata = _onnxModel.OutputMetadata;

                Log(LogLevel.Info, "=== Model Metadata ===");
                Log(LogLevel.Info, "Input Metadata:");

                bool isDynamic = false;
                int fixedInputSize = 0;

                _inputName = _onnxModel.InputNames[0];

                foreach (var kvp in inputMetadata)
                {
                    string dimensionsStr = string.Join("x", kvp.Value.Dimensions);
                    Log(LogLevel.Info, $"  Name: {kvp.Key}, Dimensions: {dimensionsStr}");
                }

                var inputDims = inputMetadata[_inputName].Dimensions;
                if (inputDims.Length == 4)
                {
                    // Only a dynamic height/width makes the model size-selectable; a
                    // dynamic batch axis alone still means a fixed input size.
                    if (inputDims[2] <= 0 || inputDims[3] <= 0)
                    {
                        isDynamic = true;
                    }
                    else if (inputDims[2] != inputDims[3])
                    {
                        Log(LogLevel.Error,
                            $"Model input is {inputDims[3]}x{inputDims[2]}; only square inputs are supported. Re-export with a square imgsz.",
                            true, 10000);
                        return false;
                    }
                    else
                    {
                        fixedInputSize = inputDims[2];
                    }
                }
                else if (inputDims.Any(d => d <= 0))
                {
                    isDynamic = true;
                }

                Log(LogLevel.Info, "Output Metadata:");
                foreach (var kvp in outputMetadata)
                {
                    string dimensionsStr = string.Join("x", kvp.Value.Dimensions);
                    Log(LogLevel.Info, $"  Name: {kvp.Key}, Dimensions: {dimensionsStr}");
                }

                IsDynamicModel = isDynamic;
                CurrentModelIsDynamic = isDynamic;

                if (IsDynamicModel)
                {
                    // For dynamic models, calculate NUM_DETECTIONS based on selected image size
                    NUM_DETECTIONS = CalculateNumDetections(IMAGE_SIZE);
                    LoadClasses();
                    ImageSizeUpdated?.Invoke(IMAGE_SIZE);
                    Log(LogLevel.Info, $"Loaded dynamic model - using selected image size {IMAGE_SIZE}x{IMAGE_SIZE} with {NUM_DETECTIONS} detections", true, 3000);
                }
                else
                {
                    // For fixed models, auto-adjust image size if needed
                    ModelFixedSize = fixedInputSize;

                    // Supported sizes: every multiple of 32 from 160 to 1024 (YOLO stride).
                    var supportedSizes = new[]
                    {
                        "1024", "992", "960", "928", "896", "864", "832", "800",
                        "768", "736", "704", "672", "640", "608", "576", "544",
                        "512", "480", "448", "416", "384", "352", "320", "288",
                        "256", "224", "192", "160"
                    };
                    var fixedSizeStr = fixedInputSize.ToString();

                    if (!supportedSizes.Contains(fixedSizeStr))
                    {
                        Log(LogLevel.Error,
                            $"Model requires unsupported size {fixedInputSize}x{fixedInputSize}. Supported sizes are: {string.Join(", ", supportedSizes)}",
                            true, 10000);
                        return false;
                    }

                    // Always calculate NUM_DETECTIONS based on the model's fixed size
                    NUM_DETECTIONS = CalculateNumDetections(fixedInputSize);
                    _currentImageSize = fixedInputSize;

                    if (fixedInputSize != int.Parse(Dictionary.dropdownState["Image Size"]))
                    {
                        // Auto-adjust the image size to match the model
                        Log(LogLevel.Warning,
                            $"Fixed-size model expects {fixedInputSize}x{fixedInputSize}. Automatically adjusting Image Size setting.",
                            true, 3000);

                        Dictionary.dropdownState["Image Size"] = fixedSizeStr;

                        // Update the UI dropdown if it exists
                        Application.Current?.Dispatcher.BeginInvoke(() =>
                        {
                            try
                            {
                                // Find the MainWindow and update the dropdown
                                var mainWindow = Application.Current.Windows.OfType<MainWindow>().FirstOrDefault();
                                mainWindow?.UpdateImageSizeDropdown(fixedSizeStr);
                            }
                            catch { }
                        });
                    }

                    ImageSizeUpdated?.Invoke(fixedInputSize);
                    LoadClasses();
                }

                if (!ConfigureOutputLayout(outputMetadata))
                    return false;

                if (!IsDynamicModel)
                {
                    Log(LogLevel.Info, $"Loaded fixed-size model: {fixedInputSize}x{fixedInputSize}", true, 2000);
                }

                // Notify UI about dynamic model status
                DynamicModelStatusChanged?.Invoke(IsDynamicModel);

                return true;
            }

            return false;
        }

        private bool ConfigureOutputLayout(IReadOnlyDictionary<string, NodeMetadata> outputMetadata)
        {
            string primaryName = _onnxModel!.OutputNames[0];
            // Only the detection head is used; not requesting mask prototypes and other
            // side outputs lets ONNX Runtime skip computing them.
            _outputNames = new List<string> { primaryName };

            string task = GetModelMetadataValue("task") ?? "";
            string? notDetector = task.ToLowerInvariant() switch
            {
                "classify" => "a classification model",
                "semantic" => "a semantic segmentation model",
                "depth" => "a depth estimation model",
                _ => null
            };
            if (notDetector != null)
            {
                Log(LogLevel.Error,
                    $"This is {notDetector}, not a detection model. Export a YOLO detect, segment, pose or OBB model instead.",
                    true, 10000);
                return false;
            }

            _taskFromMetadata = !string.IsNullOrWhiteSpace(task);
            _extraChannels = GetExtraChannels(task, outputMetadata, primaryName);
            _orientedBoxes = task.Equals("obb", StringComparison.OrdinalIgnoreCase);
            _end2endHint = bool.TryParse(GetModelMetadataValue("end2end")?.Trim(), out bool end2end) ? end2end : null;
            _metadataClassCount = _modelClasses.Count > 0 ? _modelClasses.Keys.Max() + 1 : 0;
            _outputLayout = null;
            _layoutErrorLogged = false;

            int[] dims = outputMetadata[primaryName].Dimensions;
            if (ModelOutputLayout.TryResolve(dims, IMAGE_SIZE, _metadataClassCount, _extraChannels, _orientedBoxes, _end2endHint, out var layout, out var error))
            {
                ApplyOutputLayout(layout!);
                return FitImageSizeToTopK(layout!, dims);
            }

            if (error != null)
            {
                Log(LogLevel.Error,
                    $"Unsupported model output {string.Join("x", dims)}: {error}.\nSupported: YOLOv5, v7, v8, v9, v10, v11, v12, v13 and YOLO26 detect / segment / pose / OBB ONNX exports.",
                    true, 10000);
                return false;
            }

            Log(LogLevel.Info, $"Output shape {string.Join("x", dims)} is dynamic; the layout will be detected from the first frame.");
            return true;
        }

        /// <summary>
        /// A dynamic-size NMS-free export (YOLO26 nms=False, YOLOv10) keeps a fixed top-K of its anchors, and ONNX Runtime
        /// fails every frame when the image size has fewer anchors than K (K = 1000 needs at least 224). Raises the image
        /// size to the smallest one that works, like a fixed-size model's own size is applied.
        /// </summary>
        private bool FitImageSizeToTopK(ModelOutputLayout layout, int[] dims)
        {
            if (!IsDynamicModel || layout.Format != OutputFormat.EndToEnd || _end2endHint == false) return true;
            int topK = layout.BoxCount(dims);
            if (topK <= 0 || CalculateNumDetections(IMAGE_SIZE) >= topK) return true;

            int size = IMAGE_SIZE;
            while (size <= 1024 && CalculateNumDetections(size) < topK) size += 32;
            if (size > 1024)
            {
                Log(LogLevel.Error, $"This model keeps {topK} boxes, more than any image size up to 1024 has. Export it again with a smaller max_det.", true, 10000);
                return false;
            }

            string sizeText = size.ToString();
            Log(LogLevel.Warning,
                $"This end-to-end model keeps its best {topK} boxes, so it needs an image size of at least {size}. Image size set to {size}.",
                true, 5000);
            _currentImageSize = size;
            NUM_DETECTIONS = CalculateNumDetections(size);
            Dictionary.dropdownState["Image Size"] = sizeText;
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    Application.Current.Windows.OfType<MainWindow>().FirstOrDefault()?.UpdateImageSizeDropdown(sizeText);
                }
                catch { }
            });
            ImageSizeUpdated?.Invoke(size);
            return true;
        }

        private void ApplyOutputLayout(ModelOutputLayout layout)
        {
            _outputLayout = layout;
            NUM_CLASSES = layout.NumClasses;
            Log(LogLevel.Info, $"Model output layout: {layout.Describe()}");

            // Without task metadata the shape alone can't tell classes from keypoints or an OBB angle (a segmentation
            // model is still known by its mask output), so the first frames decide, and the Target Class list waits
            // for them rather than offering channels that may not be classes
            _scoreChecksLeft = !_taskFromMetadata && _extraChannels == 0
                && layout.Format != OutputFormat.EndToEnd && layout.NumClasses > 1 ? ScoreCheckFrames : 0;
            if (_scoreChecksLeft == 0) PublishClasses(layout);
        }

        /// <summary>
        /// Names every class of the layout for the Target Class list (generic names where the metadata has none) and
        /// drops generic names for channels that aren't classes.
        /// </summary>
        private void PublishClasses(ModelOutputLayout layout)
        {
            if (_metadataClassCount > 0 && _metadataClassCount != layout.NumClasses && layout.Format != OutputFormat.EndToEnd)
            {
                Log(LogLevel.Warning,
                    $"Model metadata lists {_metadataClassCount} class(es) but the output has {layout.NumClasses}; using the output.");
            }

            bool changed = false;
            for (int id = 0; id < layout.NumClasses; id++)
            {
                if (_modelClasses.TryAdd(id, $"Class_{id}"))
                    changed = true;
            }
            foreach (int id in _modelClasses.Where(c => c.Key >= layout.NumClasses && c.Value == $"Class_{c.Key}").Select(c => c.Key).ToList())
            {
                _modelClasses.Remove(id);
                changed = true;
            }
            if (changed)
                ClassesUpdated?.Invoke(new Dictionary<int, string>(_modelClasses));
        }

        /// <summary>
        /// A model without task metadata (stripped, or made by a tool that writes none) can't say that its trailing
        /// values are keypoints or an angle, so the shape alone reads them as extra classes, with "scores" in the
        /// hundreds. Real frames show where the class scores end: keypoints show it on the first frame, an OBB angle
        /// can take a few. Runs on the AI loop thread, before the frame's boxes are read.
        /// </summary>
        private void CheckClassScores(Tensor<float> outputTensor)
        {
            var layout = _outputLayout;
            if (layout == null) { _scoreChecksLeft = 0; return; }
            bool firstCheck = _scoreChecksLeft == ScoreCheckFrames;
            _scoreChecksLeft--;

            int boxCount = layout.BoxCount(outputTensor.Dimensions);
            ReadOnlySpan<float> data = outputTensor is DenseTensor<float> dense
                ? dense.Buffer.Span
                : outputTensor.ToArray();
            var trimmed = layout.WithClassesFromScores(data, boxCount);
            if (trimmed == null)
            {
                // Every class channel looks like scores so far: name them now, the list can't wait for every check
                if (firstCheck) PublishClasses(layout);
                return;
            }

            _scoreChecksLeft = 0;
            _outputLayout = trimmed;
            NUM_CLASSES = trimmed.NumClasses;
            PublishClasses(trimmed);

            int extra = trimmed.Channels - trimmed.ClassStart - trimmed.NumClasses;
            string rest = trimmed.AngleIndex >= 0
                ? "the last one is read as the box's rotation angle"
                : $"the other {extra} (keypoints or similar) are ignored";
            Log(LogLevel.Warning,
                $"The model has no task metadata. Only {trimmed.NumClasses} of its values per box are class scores; {rest}.");
            Log(LogLevel.Info, $"Model output layout: {trimmed.Describe()}");
        }

        private int GetExtraChannels(string task, IReadOnlyDictionary<string, NodeMetadata> outputMetadata, string primaryName)
        {
            // Segmentation heads append one coefficient per mask prototype; the
            // prototype output's channel count says how many.
            int[]? protoDims = outputMetadata
                .Where(o => o.Key != primaryName)
                .Select(o => o.Value.Dimensions)
                .FirstOrDefault(d => d.Length == 4);

            if (task.Equals("segment", StringComparison.OrdinalIgnoreCase) || protoDims != null)
                return protoDims != null && protoDims[1] > 0 ? protoDims[1] : 32;

            if (task.Equals("pose", StringComparison.OrdinalIgnoreCase))
            {
                // kpt_shape is stored like "[17, 3]": keypoints x values per keypoint.
                string kptShape = GetModelMetadataValue("kpt_shape") ?? "[17, 3]";
                int product = 1;
                foreach (var part in kptShape.Split(new[] { '[', ']', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (int.TryParse(part, out int value) && value > 0)
                        product *= value;
                }
                return product > 1 ? product : 51;
            }

            if (task.Equals("obb", StringComparison.OrdinalIgnoreCase))
                return 1;

            return 0;
        }

        private string? GetModelMetadataValue(string key)
        {
            try
            {
                var map = _onnxModel?.ModelMetadata?.CustomMetadataMap;
                return map != null && map.TryGetValue(key, out string? value) ? value : null;
            }
            catch
            {
                return null;
            }
        }

        private void LoadClasses()
        {
            if (_onnxModel == null) return;
            _modelClasses.Clear();

            try
            {
                var metadata = _onnxModel.ModelMetadata;

                if (metadata != null &&
                    metadata.CustomMetadataMap.TryGetValue("names", out string? value) &&
                    !string.IsNullOrEmpty(value))
                {
                    JObject data = JObject.Parse(value);
                    if (data != null && data.Type == JTokenType.Object)
                    {
                        //int maxClassId = -1;
                        foreach (var item in data)
                        {
                            if (int.TryParse(item.Key, out int classId) && item.Value.Type == JTokenType.String)
                            {
                                _modelClasses[classId] = item.Value.ToString();
                            }
                        }
                        NUM_CLASSES = _modelClasses.Count > 0 ? _modelClasses.Keys.Max() + 1 : 1;
                        Log(LogLevel.Info, $"Loaded {_modelClasses.Count} class(es) from model metadata: {data.ToString(Newtonsoft.Json.Formatting.None)}", false);
                    }
                    else
                    {
                        Log(LogLevel.Error, "Model metadata 'names' field is not a valid JSON object.", true);
                    }
                }
                else
                {
                    // Class count is read from the output shape instead, with generic names.
                    Log(LogLevel.Warning, "Model metadata does not contain 'names'; using generic class names.");
                }
                ClassesUpdated?.Invoke(new Dictionary<int, string>(_modelClasses));
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Error loading classes: {ex.Message}", true);
            }
        }

        #endregion Models

        #region AI

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ShouldPredict() =>
            Dictionary.toggleState["Show Detected Player"] ||
            Dictionary.toggleState["Constant AI Tracking"] ||
            InputBindingManager.IsHoldingBinding("Aim Keybind") ||
            InputBindingManager.IsHoldingBinding("Second Aim Keybind");

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ShouldProcess() =>
            Dictionary.toggleState["Aim Assist"] ||
            Dictionary.toggleState["Show Detected Player"] ||
            Dictionary.toggleState["Auto Trigger"];

        /// <summary>Aim assist may move the mouse right now (the same check as <see cref="HandleAim"/>).</summary>
        private static bool AimEngaged() =>
            Dictionary.toggleState["Aim Assist"] &&
            (Dictionary.toggleState["Constant AI Tracking"] ||
             InputBindingManager.IsHoldingBinding("Aim Keybind") ||
             InputBindingManager.IsHoldingBinding("Second Aim Keybind"));

        private void PublishAimState(bool engaged, Prediction? target)
        {
            // Boxes are in capture pixels: the crosshair is the middle of this frame's scan square
            float cross = (_frameScan > 0 ? _frameScan : IMAGE_SIZE) / 2f;
            bool onTarget = target != null && AimStateTracker.IsOnTarget(target.Rectangle, cross, cross);
            long now = Stopwatch.GetTimestamp();
            var state = _aimStateTracker.Update(engaged, target != null, target?.IsPredicted == true, onTarget,
                now / (double)Stopwatch.Frequency);
            AimState.Publish(state, _aimStateTracker.LockSerial, now);
        }

        /// <summary>
        /// The AI thread's loop. It stays on this one thread and never awaits onto the thread pool: ONNX Runtime keeps
        /// TensorRT's (and CUDA's) working memory per thread that runs the model and doesn't give it back (measured with
        /// TensorRT 10.16: about 21 MB of RAM and 20 MB of graphics memory per thread), so a loop that moved between
        /// pool threads kept growing.
        /// </summary>
        private void StartAiLoopThread()
        {
            var thread = new Thread(AiLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal // Higher priority for AI thread
            };
            _aiLoopThread = thread;
            thread.Start();
        }

        private void AiLoop()
        {
            Stopwatch stopwatch = new();
            DetectedPlayerWindow? DetectedPlayerOverlay = Dictionary.DetectedPlayerOverlay;
            bool wasAiming = false;
            int failuresInARow = 0;     // only a frame that ran the model all the way through resets this
            long lastNotice = 0;

            while (_isAiLoopRunning)
            {
                DetectedPlayerOverlay = Dictionary.DetectedPlayerOverlay ?? DetectedPlayerOverlay;
                try
                {
                    if (AiLoopOnce(stopwatch, DetectedPlayerOverlay, ref wasAiming)) failuresInARow = 0;
#if !WHALES_DIRECTML
                    if (_handOverLoopThread)
                    {
                        // Switched to TensorRT: carry on in a new thread. ONNX Runtime keeps the CUDA session's working
                        // state per thread that ran it (GBs with cuDNN), and only lets it go when that thread ends
                        _handOverLoopThread = false;
                        if (wasAiming)
                        {
                            try { DisableOverlay(DetectedPlayerOverlay!); PublishAimState(false, null); } catch { }
                        }
                        if (_isAiLoopRunning) StartAiLoopThread();
                        return;
                    }
#endif
                }
                catch (ThreadInterruptedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // One bad frame mustn't end detection (or close Whales): say so, wait a moment, carry on.
                    // Nothing in here may throw: an exception leaving this thread would close Whales.
                    if (!_isAiLoopRunning) break;   // the manager is being replaced: that frame was cut off, not broken
                    failuresInARow++;
                    if (failuresInARow == 1)
                    {
                        // Don't leave the last target's box (or an aim lock) on screen while frames fail
                        wasAiming = false;
                        try { DisableOverlay(DetectedPlayerOverlay!); PublishAimState(false, null); } catch { }
                    }
                    if (lastNotice == 0 || Stopwatch.GetElapsedTime(lastNotice).TotalSeconds >= 10)
                    {
                        lastNotice = Stopwatch.GetTimestamp();
                        try
                        {
                            Log(LogLevel.Error, $"Detection hit an error{(failuresInARow > 1 ? $" ({failuresInARow} frames in a row)" : "")}: {ex.Message}", true, 6000);
                        }
                        catch { }
                    }
                    try { Thread.Sleep(failuresInARow < 10 ? 10 : 200); }
                    catch (ThreadInterruptedException) { break; }
                }
            }
        }

        /// <summary>One pass of the AI loop. True when it ran the model on a new picture all the way through.</summary>
        private bool AiLoopOnce(Stopwatch stopwatch, DetectedPlayerWindow? DetectedPlayerOverlay, ref bool wasAiming)
        {
            bool ranFrame = false;

            // A size change or Dispose() is replacing this manager: wait for it (without spinning a core)
            if (_sizeChangePending)
            {
                Thread.Sleep(1);
                return ranFrame;
            }

#if !WHALES_DIRECTML
            if (_pendingTensorRt != null) SwitchToTensorRt();
#endif

            stopwatch.Restart();

            // Handle any pending display changes
            _captureManager.HandlePendingDisplayChanges();

            using (Benchmark("AILoopIteration"))
            {
                UpdateFOV();

                // The live view on Home also runs the model while you're not aiming, but only to show
                // what it sees: no aiming, clicking, overlay or training images in that case.
                // Nothing aims while the exclusion zone editor is open (its mouse buttons are the aim keys).
                bool aiming = ShouldProcess() && ShouldPredict() && !ExclusionZones.EditorOpen;
                bool aimEngaged = aiming && AimEngaged();
                bool previewOnly = !aiming && LivePreview.Active;

                // Only aiming frames update or hide the detected-player overlay: when aiming stops (the zone
                // editor opening while a target is on screen), clear the last box once or it stays frozen there
                if (wasAiming && !aiming) DisableOverlay(DetectedPlayerOverlay!);
                wasAiming = aiming;

                // Just watching the live view doesn't need every frame: cap it (aiming is never capped)
                if (previewOnly)
                {
                    double waitMs = LivePreviewIntervalMs - Stopwatch.GetElapsedTime(_lastPreviewRun).TotalMilliseconds;
                    if (waitMs > 0)
                    {
                        Thread.Sleep(TimeSpan.FromMilliseconds(Math.Min(waitMs, LivePreviewIntervalMs)));
                        return ranFrame;
                    }
                    _lastPreviewRun = Stopwatch.GetTimestamp();
                }

                if (aiming || previewOnly)
                {
                    {
                        _previewOnlyFrame = previewOnly;
                        Prediction? closestPrediction;
                        using (Benchmark("GetClosestPrediction"))
                        {
                            closestPrediction = GetClosestPrediction();
                        }

                        // Same picture as last time (or nothing captured): don't count it, don't aim
                        // again on stale data, and leave the overlay as it is
                        if (_lastCaptureStatus != CaptureStatus.NewFrame)
                        {
                            // An unchanged screen means an unchanged aim state. A failed capture saw nothing,
                            // so it must not keep a lock (or any target) alive.
                            if (aimEngaged && _lastCaptureStatus == CaptureStatus.NoNewFrame)
                                AimState.Touch(Stopwatch.GetTimestamp());
                            else
                                PublishAimState(aimEngaged, null);
                            if (_lastCaptureStatus == CaptureStatus.Failed)
                                Thread.Sleep(1);
                            return ranFrame;
                        }

                        CountFrame(previewOnly);
                        ranFrame = true;
                        PublishAimState(aimEngaged, closestPrediction);

                        if (previewOnly)
                        {
                            RecordFrame(stopwatch, previewOnly: true);
                            return ranFrame;
                        }

                        if (closestPrediction == null)
                        {
                            RecordFrame(stopwatch, previewOnly: false);
                            DisableOverlay(DetectedPlayerOverlay!);
                            return ranFrame;
                        }

                        // Don't auto-fire at a sticky-aim stand-in for a target that isn't visible
                        if (!closestPrediction.IsPredicted)
                        {
                            using (Benchmark("AutoTrigger"))
                            {
                                AutoTrigger().GetAwaiter().GetResult();
                            }
                        }

                        using (Benchmark("CalculateCoordinates"))
                        {
                            CalculateCoordinates(DetectedPlayerOverlay, closestPrediction, _scaleX, _scaleY);
                        }
                        MouseManager.AimUnitsPerPixelX = _scaleX;
                        MouseManager.AimUnitsPerPixelY = _scaleY;

                        // Never steer towards a guessed position: the guess can't account for how far the
                        // camera has already turned, so aiming at it pushes the crosshair past the target.
                        // Sticky aim only keeps the lock through the gap: on those frames HandleAim holds the
                        // mouse but keeps the aim's clock running, so the gap doesn't restart the movement path
                        // when the target is seen again. Aiming resumes then.
                        using (Benchmark("HandleAim"))
                        {
                            HandleAim(closestPrediction);
                        }

                        totalTime += stopwatch.ElapsedTicks;
                        iterationCount++;
                        RecordFrame(stopwatch, previewOnly: false);
                    }
                }
                else
                {
                    PublishAimState(false, null);
                    // No work to do—sleep briefly to free up CPU
                    Thread.Sleep(1);
                }
            }

            stopwatch.Stop();
            return ranFrame;
        }

        #region AI Loop Functions

        /// <summary>Adds this frame to the Performance page's history (lock-free, no allocation).</summary>
        private void RecordFrame(Stopwatch loop, bool previewOnly) =>
            PerfHistory.Record((float)TicksToMs(Interlocked.Read(ref _lastInferenceTicks)), (float)TicksToMs(_captureManager.LastCopyTicks),
                (float)loop.Elapsed.TotalMilliseconds, previewOnly, _perfEngine);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private async Task AutoTrigger()
        {
            // if auto trigger is disabled,
            // or if the aim keybinds are not held,
            // or if constant AI tracking is enabled,
            // we check for spray release and return
            if (!Dictionary.toggleState["Auto Trigger"] ||
                !(InputBindingManager.IsHoldingBinding("Aim Keybind") && !InputBindingManager.IsHoldingBinding("Second Aim Keybind")) ||
                Dictionary.toggleState["Constant AI Tracking"]) // this logic is a bit weird, but it works.
                                                                // but it might need to be revised
            {
                CheckSprayRelease();
                return;
            }


            if (Dictionary.toggleState["Spray Mode"])
            {
                await MouseManager.DoTriggerClick(LastDetectionBox);
                return;
            }


            if (Dictionary.toggleState["Cursor Check"])
            {
                var mousePos = WinAPICaller.GetCursorPosition();

                if (!DisplayManager.IsPointInCurrentDisplay(new System.Windows.Point(mousePos.X, mousePos.Y)))
                {
                    return;
                }

                if (LastDetectionBox.Contains(mousePos.X, mousePos.Y))
                {
                    await MouseManager.DoTriggerClick(LastDetectionBox);
                }
            }
            else
            {
                await MouseManager.DoTriggerClick();
            }

            if (!Dictionary.toggleState["Aim Assist"] || !Dictionary.toggleState["Show Detected Player"]) return;

        }
        private void CheckSprayRelease()
        {
            if (!Dictionary.toggleState["Spray Mode"]) return;

            // if auto trigger is disabled, we reset the spray state
            // if the aim keybinds are not held, we reset the spray state
            bool shouldSpray = Dictionary.toggleState["Auto Trigger"] &&
                (InputBindingManager.IsHoldingBinding("Aim Keybind") && InputBindingManager.IsHoldingBinding("Second Aim Keybind")); //||
                                                                                                                                     //Dictionary.toggleState["Constant AI Tracking"];

            // spray mode might need to be revised - taylor
            if (!shouldSpray)
            {
                MouseManager.ResetSprayState();
            }
        }

        private void UpdateFOV()
        {
            if (Dictionary.dropdownState["Detection Area Type"] == "Closest to Mouse" && Dictionary.toggleState["FOV"])
            {
                var mousePosition = WinAPICaller.GetCursorPosition();

                // Check if mouse is on the current display
                if (!DisplayManager.IsPointInCurrentDisplay(new System.Windows.Point(mousePosition.X, mousePosition.Y)))
                {
                    // Mouse is on a different display - don't update FOV position
                    return;
                }

                // Translate mouse position relative to current display
                var displayRelativeX = mousePosition.X - DisplayManager.ScreenLeft;
                var displayRelativeY = mousePosition.Y - DisplayManager.ScreenTop;

                Application.Current?.Dispatcher.BeginInvoke(() =>
                    Dictionary.FOVWindow.FOVStrictEnclosure.Margin = new Thickness(
                        Convert.ToInt16(displayRelativeX / WinAPICaller.scalingFactorX) - 512, // half the FOV ring's 1024 box (FOV.xaml), not the model's size
                        Convert.ToInt16(displayRelativeY / WinAPICaller.scalingFactorY) - 512, 0, 0));
            }
        }

        private static void DisableOverlay(DetectedPlayerWindow? DetectedPlayerOverlay)
        {
            var overlay = DetectedPlayerOverlay ?? Dictionary.DetectedPlayerOverlay;
            if (overlay == null || !Dictionary.toggleState["Show Detected Player"]) return;

            Application.Current.Dispatcher.Invoke(() =>
            {
                if (Dictionary.toggleState["Show AI Confidence"])
                {
                    overlay!.DetectedPlayerConfidence.Opacity = 0;
                }

                if (Dictionary.toggleState["Show Tracers"])
                {
                    overlay!.DetectedTracers.Opacity = 0;
                }

                overlay!.DetectedPlayerFocus.Opacity = 0;
            });
        }

        private void UpdateOverlay(DetectedPlayerWindow DetectedPlayerOverlay, Prediction closestPrediction)
        {
            var scalingFactorX = WinAPICaller.scalingFactorX;
            var scalingFactorY = WinAPICaller.scalingFactorY;

            // Convert screen coordinates to display-relative coordinates
            var displayRelativeX = LastDetectionBox.X - DisplayManager.ScreenLeft;
            var displayRelativeY = LastDetectionBox.Y - DisplayManager.ScreenTop;

            // Calculate center position in display-relative coordinates
            var centerX = Convert.ToInt16(displayRelativeX / scalingFactorX) + (LastDetectionBox.Width / 2.0);
            var centerY = Convert.ToInt16(displayRelativeY / scalingFactorY);

            Application.Current.Dispatcher.Invoke(() =>
            {
                if (Dictionary.toggleState["Show AI Confidence"])
                {
                    DetectedPlayerOverlay.DetectedPlayerConfidence.Opacity = 1;
                    DetectedPlayerOverlay.DetectedPlayerConfidence.Content = $"{closestPrediction.ClassName}: {Math.Round((AIConf * 100), 2)}%";

                    var labelEstimatedHalfWidth = DetectedPlayerOverlay.DetectedPlayerConfidence.ActualWidth / 2.0;
                    DetectedPlayerOverlay.DetectedPlayerConfidence.Margin = new Thickness(
                        centerX - labelEstimatedHalfWidth,
                        centerY - DetectedPlayerOverlay.DetectedPlayerConfidence.ActualHeight - 2, 0, 0);
                }
                var showTracers = Dictionary.toggleState["Show Tracers"];
                DetectedPlayerOverlay.DetectedTracers.Opacity = showTracers ? 1 : 0;
                if (showTracers)
                {
                    var tracerPosition = Dictionary.dropdownState["Tracer Position"];

                    var boxTop = centerY;
                    var boxBottom = centerY + LastDetectionBox.Height;
                    var boxHorizontalCenter = centerX;
                    var boxVerticalCenter = centerY + (LastDetectionBox.Height / 2.0);
                    var boxLeft = centerX - (LastDetectionBox.Width / 2.0);
                    var boxRight = centerX + (LastDetectionBox.Width / 2.0);

                    switch (tracerPosition)
                    {
                        case "Top":
                            DetectedPlayerOverlay.DetectedTracers.X2 = boxHorizontalCenter;
                            DetectedPlayerOverlay.DetectedTracers.Y2 = boxTop;
                            break;

                        case "Bottom":
                            DetectedPlayerOverlay.DetectedTracers.X2 = boxHorizontalCenter;
                            DetectedPlayerOverlay.DetectedTracers.Y2 = boxBottom;
                            break;

                        case "Middle":
                            var screenHorizontalCenter = DisplayManager.ScreenWidth / (2.0 * WinAPICaller.scalingFactorX);
                            if (boxHorizontalCenter < screenHorizontalCenter)
                            {
                                // if the box is on the left half of the screen, aim for the right-middle of the box
                                DetectedPlayerOverlay.DetectedTracers.X2 = boxRight;
                                DetectedPlayerOverlay.DetectedTracers.Y2 = boxVerticalCenter;
                            }
                            else
                            {
                                // if the box is on the right half, aim for the left-middle
                                DetectedPlayerOverlay.DetectedTracers.X2 = boxLeft;
                                DetectedPlayerOverlay.DetectedTracers.Y2 = boxVerticalCenter;
                            }
                            break;

                        default:
                            // default to the bottom-center if the setting is unrecognized
                            DetectedPlayerOverlay.DetectedTracers.X2 = boxHorizontalCenter;
                            DetectedPlayerOverlay.DetectedTracers.Y2 = boxBottom;
                            break;
                    }
                }

                DetectedPlayerOverlay.Opacity = Dictionary.sliderSettings["Opacity"];

                DetectedPlayerOverlay.DetectedPlayerFocus.Opacity = 1;
                DetectedPlayerOverlay.DetectedPlayerFocus.Margin = new Thickness(
                    centerX - (LastDetectionBox.Width / 2.0), centerY, 0, 0);
                DetectedPlayerOverlay.DetectedPlayerFocus.Width = LastDetectionBox.Width;
                DetectedPlayerOverlay.DetectedPlayerFocus.Height = LastDetectionBox.Height;
            });
        }

        private void CalculateCoordinates(DetectedPlayerWindow DetectedPlayerOverlay, Prediction closestPrediction, float scaleX, float scaleY)
        {
            AIConf = closestPrediction.Confidence;

            if (Dictionary.toggleState["Show Detected Player"] && Dictionary.DetectedPlayerOverlay != null)
            {
                using (Benchmark("UpdateOverlay"))
                {
                    UpdateOverlay(DetectedPlayerOverlay!, closestPrediction);
                }
                if (!Dictionary.toggleState["Aim Assist"]) return;
            }

            double YOffset = Dictionary.sliderSettings["Y Offset (Up/Down)"];
            double XOffset = Dictionary.sliderSettings["X Offset (Left/Right)"];

            double YOffsetPercentage = Dictionary.sliderSettings["Y Offset (%)"];
            double XOffsetPercentage = Dictionary.sliderSettings["X Offset (%)"];

            // The box is in capture pixels. Shift it so the crosshair (the scan square's middle) lands where the model's
            // middle would, then scale by screen size / model size as before: the scan size doesn't change the aim's
            // strength, and with scan = model size nothing moves.
            float shift = ((_frameScan > 0 ? _frameScan : IMAGE_SIZE) - IMAGE_SIZE) / 2f;
            var rect = closestPrediction.Rectangle;   // a copy (struct)
            rect.Offset(-shift, -shift);

            if (Dictionary.toggleState["X Axis Percentage Adjustment"])
            {
                detectedX = (int)((rect.X + (rect.Width * (XOffsetPercentage / 100))) * scaleX);
            }
            else
            {
                detectedX = (int)((rect.X + rect.Width / 2) * scaleX + XOffset);
            }

            if (Dictionary.toggleState["Y Axis Percentage Adjustment"])
            {
                detectedY = (int)((rect.Y + rect.Height - (rect.Height * (YOffsetPercentage / 100))) * scaleY + YOffset);
            }
            else
            {
                detectedY = CalculateDetectedY(scaleY, YOffset, rect);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int CalculateDetectedY(float scaleY, double YOffset, RectangleF rect)
        {
            float yBase = rect.Y;
            float yAdjustment = 0;

            switch (Dictionary.dropdownState["Aiming Boundaries Alignment"])
            {
                case "Center":
                    yAdjustment = rect.Height / 2;
                    break;

                case "Top":
                    // yBase is already at the top
                    break;

                case "Bottom":
                    yAdjustment = rect.Height;
                    break;
            }

            return (int)((yBase + yAdjustment) * scaleY + YOffset);
        }

        private void HandleAim(Prediction closestPrediction)
        {
            if (Dictionary.toggleState["Aim Assist"] &&
                (Dictionary.toggleState["Constant AI Tracking"] ||
                 Dictionary.toggleState["Aim Assist"] && InputBindingManager.IsHoldingBinding("Aim Keybind") ||
                 Dictionary.toggleState["Aim Assist"] && InputBindingManager.IsHoldingBinding("Second Aim Keybind")))
            {
                // Sticky aim's stand-in for a briefly missing target is extrapolated from its on-screen
                // speed, and during a fast swing most of that speed is our own turning. Steering at it
                // made the aim chase its own motion and swing far past (worst for targets at the FOV
                // edge, where detections drop out most). Hold the mouse until the target is seen again.
                if (closestPrediction.IsPredicted)
                {
                    MouseManager.CoastFrame();
                    return;
                }

                if (Dictionary.toggleState["Predictions"])
                {
                    HandlePredictions(kalmanPrediction, closestPrediction, detectedX, detectedY);
                }
                else
                {
                    MouseManager.MoveCrosshair(detectedX, detectedY);
                }
            }
        }

        private void HandlePredictions(KalmanPrediction kalmanPrediction, Prediction closestPrediction, int detectedX, int detectedY)
        {
            var predictionMethod = Dictionary.dropdownState["Prediction Method"];
            switch (predictionMethod)
            {
                case "Kalman Filter":
                    KalmanPrediction.Detection detection = new()
                    {
                        X = detectedX,
                        Y = detectedY,
                        Timestamp = DateTime.UtcNow
                    };

                    kalmanPrediction.UpdateKalmanFilter(detection);
                    var predictedPosition = kalmanPrediction.GetKalmanPosition();

                    MouseManager.MoveCrosshair(predictedPosition.X, predictedPosition.Y);
                    break;

                case "Shall0e's Prediction":
                    // Update position (calculates velocity internally)
                    ShalloePredictionV2.UpdatePosition(detectedX, detectedY);

                    // Get predicted position
                    MouseManager.MoveCrosshair(ShalloePredictionV2.GetSPX(), ShalloePredictionV2.GetSPY());
                    break;

                case "wisethef0x's EMA Prediction":
                    WiseTheFoxPrediction.WTFDetection wtfdetection = new()
                    {
                        X = detectedX,
                        Y = detectedY,
                        Timestamp = DateTime.UtcNow
                    };

                    wtfpredictionManager.UpdateDetection(wtfdetection);
                    var wtfpredictedPosition = wtfpredictionManager.GetEstimatedPosition();

                    // Use both predicted X and Y
                    MouseManager.MoveCrosshair(wtfpredictedPosition.X, wtfpredictedPosition.Y);
                    break;
            }
        }

        private Prediction? GetClosestPrediction(bool useMousePosition = true)
        {
            //whats these variables for? - taylor 
            //int adjustedTargetX, adjustedTargetY;

            if (Dictionary.dropdownState["Detection Area Type"] == "Closest to Mouse")
            {
                var mousePos = WinAPICaller.GetCursorPosition();

                // Check if mouse is on the current display
                if (DisplayManager.IsPointInCurrentDisplay(new System.Windows.Point(mousePos.X, mousePos.Y)))
                {
                    // Mouse is on current display, use its position
                    targetX = mousePos.X;
                    targetY = mousePos.Y;
                }
                else
                {
                    // Mouse is on different display, use center of current display
                    targetX = DisplayManager.ScreenLeft + (DisplayManager.ScreenWidth / 2);
                    targetY = DisplayManager.ScreenTop + (DisplayManager.ScreenHeight / 2);
                }
            }
            else
            {
                // Center of current display
                targetX = DisplayManager.ScreenLeft + (DisplayManager.ScreenWidth / 2);
                targetY = DisplayManager.ScreenTop + (DisplayManager.ScreenHeight / 2);
            }

            // The scan square, read once for the whole frame and resized to the model's input by the capture. Never
            // bigger than the display. (Centred on the mouse it can still reach past an edge: the capture makes that
            // part black.)
            int scan = _scanSetting > 0 ? _scanSetting : IMAGE_SIZE;
            if (DisplayManager.CurrentDisplay != null)
            {
                int fit = Math.Min(ScreenWidth, ScreenHeight);
                if (fit >= MinScanSize && scan > fit) scan = fit;
            }
            if (scan != _frameScan) _stickyTracker.Reset();   // a held target's box size changes with the scale
            _frameScan = scan;
            Rectangle detectionBox = new(targetX - scan / 2, targetY - scan / 2, scan, scan);

            IDisposableReadOnlyCollection<DisposableNamedOnnxValue>? results = null;
            Tensor<float>? outputTensor;

            try
            {
                _lastCaptureStatus = CaptureAndInfer(detectionBox, out outputTensor, out results);
                if (_lastCaptureStatus != CaptureStatus.NewFrame)
                    return null;

                if (outputTensor == null)
                {
                    Log(LogLevel.Error, "Model inference returned null output tensor.", true, 2000);
                    return null;
                }

                if (_outputLayout == null || !_outputLayout.Matches(outputTensor.Dimensions))
                {
                    if (!ModelOutputLayout.TryResolve(outputTensor.Dimensions, IMAGE_SIZE, _metadataClassCount, _extraChannels, _orientedBoxes, _end2endHint, out var layout, out var layoutError))
                    {
                        if (!_layoutErrorLogged)
                        {
                            _layoutErrorLogged = true;
                            Log(LogLevel.Error,
                                $"Unsupported model output {string.Join("x", outputTensor.Dimensions.ToArray())}: {layoutError ?? "shape could not be determined"}.",
                                true, 10000);
                        }
                        return null;
                    }
                    ApplyOutputLayout(layout!);
                }

                if (_scoreChecksLeft > 0)
                    CheckClassScores(outputTensor);

                // Calculate the FOV boundaries
                float FovSize = (float)Dictionary.sliderSettings["FOV Size"];
                // In capture pixels (FOV size is screen pixels, and capture pixels are 1:1 with the screen)
                float fovMinX = (scan - FovSize) / 2.0f;
                float fovMaxX = (scan + FovSize) / 2.0f;
                float fovMinY = (scan - FovSize) / 2.0f;
                float fovMaxY = (scan + FovSize) / 2.0f;

                //List<double[]> KDpoints;
                List<Prediction> KDPredictions;
                // Detections hidden by exclusion zones are only collected for the live view
                List<Prediction>? excluded = LivePreview.Active ? _excludedDetections : null;
                excluded?.Clear();
                using (Benchmark("PrepareKDTreeData"))
                {
                    KDPredictions = PrepareKDTreeData(outputTensor, detectionBox, fovMinX, fovMaxX, fovMinY, fovMaxY, excluded);
                }

                if (KDPredictions.Count == 0)
                {
                    SaveFrame();
                    // Sticky aim keeps following a target that just dropped out for a moment
                    Prediction? held = HandleStickyAim(null, KDPredictions, detectionBox);
                    if (held != null) UpdateDetectionBox(held, detectionBox);
                    if (LivePreview.Active) LivePreview.Publish(KDPredictions, held, FovSize, excluded, LiveZones());
                    return held;
                }

                //kdtree was replaced with linear search
                Prediction? bestCandidate = null;
                double bestDistSq = double.MaxValue;
                double center = IMAGE_SIZE / 2.0;

                // TODO: Optimize this linear search further if needed
                // TODO: Consider updating KD-Tree and adding options to switch from linear to kd.
                // we can honestly replacing linear search by letting sticky aim handle the search
                using (Benchmark("LinearSearch"))
                {
                    foreach (var p in KDPredictions)
                    {
                        var dx = p.CenterXTranslated * IMAGE_SIZE - center;
                        var dy = p.CenterYTranslated * IMAGE_SIZE - center;
                        double d2 = dx * dx + dy * dy; // dx^2 + dy^2

                        if (d2 < bestDistSq) { bestDistSq = d2; bestCandidate = p; }
                    }
                }

                Prediction? finalTarget = HandleStickyAim(bestCandidate, KDPredictions, detectionBox);
                if (LivePreview.Active) LivePreview.Publish(KDPredictions, finalTarget, FovSize, excluded, LiveZones());
                if (finalTarget != null)
                {
                    UpdateDetectionBox(finalTarget, detectionBox);
                    SaveFrame(finalTarget.IsPredicted ? null : finalTarget); // never auto-label a guessed box
                    return finalTarget;
                }

                return null;
            }
            finally
            {
                results?.Dispose();
            }
        }

        /// <summary>
        /// Captures the detection box straight into the model's input buffer and, if the screen changed, runs the model.
        /// Returns NoNewFrame/Failed without running the model when there's no new picture.
        /// </summary>
        private CaptureStatus CaptureAndInfer(Rectangle detectionBox, out Tensor<float>? outputTensor,
            out IDisposableReadOnlyCollection<DisposableNamedOnnxValue>? results)
        {
            outputTensor = null;
            results = null;
            bool keepFrame = Dictionary.toggleState["Collect Data While Playing"];

            // Dispose() takes this lock too, so the model and its input buffer can't be freed mid-frame
            lock (_inferenceLock)
            {
                if (_disposed) return CaptureStatus.Failed;

                var graph = _graphRunner;
                Span<float> input;
                if (graph != null)
                {
                    // CUDA graph: the page-locked input buffer the graph replays from
                    input = graph.Input;
                }
                else
                {
                    if (_onnxModel == null) return CaptureStatus.Failed;
                    if (_reusableTensor == null || _reusableTensor.Dimensions[2] != IMAGE_SIZE)
                    {
                        _reusableTensor = new DenseTensor<float>(new[] { 1, 3, IMAGE_SIZE, IMAGE_SIZE });
                        _reusableInputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(_inputName, _reusableTensor) };
                    }
                    input = _reusableTensor.Buffer.Span;
                }

                CaptureStatus status;
                bool inputOnGpu = false;
                using (Benchmark("ScreenGrab"))
                {
#if !WHALES_DIRECTML
                    // Straight into the model's input in graphics memory when it can (not for the live view or training
                    // images, which need the pixels on the CPU); otherwise, and whenever the GPU path can't, the CPU path
                    bool gpuCapture = Dictionary.toggleState.TryGetValue("GPU Capture", out var gpuToggle) && gpuToggle == true;
                    if (graph != null && gpuCapture && !keepFrame && !LivePreview.Active &&
                        _captureManager.CaptureIntoGpu(detectionBox, IMAGE_SIZE, graph.InputDevicePointer, graph.DeviceId) is { } gpuStatus)
                    {
                        status = gpuStatus;
                        inputOnGpu = true;
                    }
                    else
#endif
                        status = _captureManager.CaptureInto(detectionBox, input, IMAGE_SIZE, keepFrame);
                }
                if (status != CaptureStatus.NewFrame) return status;

                // Copy + convert only (excludes waiting for the screen to change)
                RecordBenchmark("CaptureToInput", _captureManager.LastCopyTicks);

                using (Benchmark("ModelInference"))
                {
                    long inferenceStart = Stopwatch.GetTimestamp();
                    if (graph != null)
                    {
                        try
                        {
                            if (inputOnGpu) graph.RunPrepared();
                            else graph.Run();
                        }
                        catch (Exception ex) when (!graph.UsesCudaGraph)
                        {
                            // A TensorRT session that stopped working with fixed buffers: run it normally from now on
                            graph.DetachSession();
                            graph.Dispose();
                            _graphRunner = null;
                            Log(LogLevel.Warning, $"TensorRT runs from CPU buffers from now on: {ex.Message}");
                            return CaptureStatus.Failed;
                        }
                        outputTensor = graph.Output;
                    }
                    else
                    {
                        results = _onnxModel!.Run(_reusableInputs, _outputNames, _modeloptions);
                        outputTensor = results[0].AsTensor<float>();
                    }
                    Interlocked.Exchange(ref _lastInferenceTicks, Stopwatch.GetTimestamp() - inferenceStart);
                }
                return CaptureStatus.NewFrame;
            }
        }

        private Prediction? HandleStickyAim(Prediction? bestCandidate, List<Prediction> detections, Rectangle detectionBox)
        {
            if (!Dictionary.toggleState["Sticky Aim"])
            {
                _stickyTracker.Reset();
                return bestCandidate;
            }

            float switchRadius = (float)Dictionary.sliderSettings["Sticky Aim Threshold"];
            return _stickyTracker.Update(detections, detectionBox.Left, detectionBox.Top, detectionBox.Width,
                switchRadius, Stopwatch.GetTimestamp());
        }
        private void UpdateDetectionBox(Prediction target, Rectangle detectionBox)
        {
            float translatedXMin = target.Rectangle.X + detectionBox.Left;
            float translatedYMin = target.Rectangle.Y + detectionBox.Top;
            LastDetectionBox = new(translatedXMin, translatedYMin,
                target.Rectangle.Width, target.Rectangle.Height);

            CenterXTranslated = target.CenterXTranslated;
            CenterYTranslated = target.CenterYTranslated;
        }
        /// <summary>This frame's exclusion zones (capture pixels), copied for the live view.</summary>
        private RectangleF[] LiveZones() =>
            _captureZoneCount == 0 ? Array.Empty<RectangleF>() : _captureZones.Take(_captureZoneCount).ToArray();

        // is it really kdtreedata though....
        /// <param name="excluded">Receives the detections an exclusion zone hid (null: don't collect them).</param>
        private List<Prediction> PrepareKDTreeData(
            Tensor<float> outputTensor,
            Rectangle detectionBox,
            float fovMinX, float fovMaxX, float fovMinY, float fovMaxY,
            List<Prediction>? excluded = null)
        {
            // Zones are stored relative to the display; the capture can move with the mouse, so convert every frame
            var zones = ExclusionZones.Current;
            _captureZoneCount = zones.Length > 0 && Dictionary.toggleState["Exclusion Zones"]
                ? ExclusionZones.ToCapture(zones, ScreenLeft, ScreenTop, ScreenWidth, ScreenHeight,
                    detectionBox.Left, detectionBox.Top, detectionBox.Width, _captureZones)
                : 0;

            // Capture pixels per model pixel: boxes are moved into capture pixels right after decoding (1 when the scan
            // size is the model's size), so everything after works on the screen's scale
            float captureScale = detectionBox.Width / (float)IMAGE_SIZE;

            float minConfidence = (float)Dictionary.sliderSettings["AI Minimum Confidence"] / 100.0f;
            string selectedClass = Dictionary.dropdownState["Target Class"];
            int selectedClassId = selectedClass == "Best Confidence" ? -1 : _modelClasses.FirstOrDefault(c => c.Value == selectedClass).Key;

            var layout = _outputLayout!;
            int numClasses = layout.NumClasses;
            if (selectedClassId >= numClasses && layout.Format != OutputFormat.EndToEnd)
                selectedClassId = -1;

            ReadOnlySpan<int> dims = outputTensor.Dimensions;
            int boxCount = layout.BoxCount(dims);
            // Read the flat buffer directly (batch 0 is first); the multi-index
            // accessor recomputes strides on every element.
            ReadOnlySpan<float> data = outputTensor is DenseTensor<float> dense
                ? dense.Buffer.Span
                : outputTensor.ToArray();

            var KDpredictions = new List<Prediction>();

            for (int i = 0; i < boxCount; i++)
            {
                if (!layout.TryReadBox(data, i, boxCount, minConfidence, selectedClassId, IMAGE_SIZE, out var decoded)) continue;

                int bestClassId = decoded.ClassId;
                float bestConfidence = decoded.Confidence;
                float x_center = decoded.CenterX, y_center = decoded.CenterY, width = decoded.Width, height = decoded.Height;

                if (captureScale != 1f)
                {
                    x_center *= captureScale;
                    y_center *= captureScale;
                    width *= captureScale;
                    height *= captureScale;
                }

                float x_min = x_center - width / 2;
                float y_min = y_center - height / 2;
                float x_max = x_center + width / 2;
                float y_max = y_center + height / 2;

                if (x_min < fovMinX || x_max > fovMaxX || y_min < fovMinY || y_max > fovMaxY) continue;

                // Exclusion zones test the box centre in capture pixels (detectedX/Y are not screen positions)
                bool inZone = _captureZoneCount > 0 && ExclusionZones.ContainsPoint(_captureZones, _captureZoneCount, x_center, y_center);
                if (inZone && excluded == null) continue;

                RectangleF rect = new(x_min, y_min, width, height);
                Prediction prediction = new()
                {
                    Rectangle = rect,
                    Confidence = bestConfidence,
                    ClassId = bestClassId,
                    ClassName = _modelClasses.GetValueOrDefault(bestClassId, $"Class_{bestClassId}"),
                    CenterXTranslated = x_center / detectionBox.Width,
                    CenterYTranslated = y_center / detectionBox.Height,
                    ScreenCenterX = detectionBox.Left + x_center,
                    ScreenCenterY = detectionBox.Top + y_center
                };

                //KDpoints.Add(new double[] { x_center, y_center });
                if (inZone) excluded!.Add(prediction);
                else KDpredictions.Add(prediction);
            }

            return KDpredictions;
        }

        #endregion AI Loop Functions

        #endregion AI

        #region Screen Capture

        private void SaveFrame(Prediction? DoLabel = null)
        {
            // Only save frames if "Collect Data While Playing" is enabled, and never from frames
            // that only ran for the live view
            if (!Dictionary.toggleState["Collect Data While Playing"] || _previewOnlyFrame) return;

            // Skip if we're in constant tracking mode (unless auto-labeling is enabled)
            if (Dictionary.toggleState["Constant AI Tracking"] && !Dictionary.toggleState["Auto Label Data"]) return;

            // Cooldown check
            if ((DateTime.Now - lastSavedTime).TotalMilliseconds < SAVE_FRAME_COOLDOWN_MS) return;

            // The capture keeps a picture only while training images are being collected
            using var frame = _captureManager.CopyLastFrame();
            try
            {
                if (frame == null) return;

                // Accessing Width/Height will throw if bitmap is disposed
                int width = frame.Width;
                int height = frame.Height;
                if (width <= 0 || height <= 0) return;

                lastSavedTime = DateTime.Now;
                string uuid = Guid.NewGuid().ToString();
                string imagePath = Path.Combine("bin", "images", $"{uuid}.jpg");

                // Save synchronously to avoid "Object is currently in use elsewhere" error
                frame.Save(imagePath, ImageFormat.Jpeg);

                if (Dictionary.toggleState["Auto Label Data"] && DoLabel != null)
                {
                    var labelPath = Path.Combine("bin", "labels", $"{uuid}.txt");

                    float x = (DoLabel!.Rectangle.X + DoLabel.Rectangle.Width / 2) / width;
                    float y = (DoLabel!.Rectangle.Y + DoLabel.Rectangle.Height / 2) / height;
                    float labelWidth = DoLabel.Rectangle.Width / width;
                    float labelHeight = DoLabel.Rectangle.Height / height;

                    File.WriteAllText(labelPath, $"{DoLabel.ClassId} {x} {y} {labelWidth} {labelHeight}");
                }
            }
            catch (ArgumentException)
            {
                // Bitmap was disposed or invalid - silently ignore
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"SaveFrame failed: {ex.Message}");
            }
        }



        #endregion Screen Capture

        public void Dispose()
        {
            // Signal that we're shutting down
            lock (_sizeLock)
            {
                _sizeChangePending = true;
            }

            // Stop the loop. It ends after the frame it's on; a short wait only, because that frame may be waiting for
            // this (UI) thread to update an overlay. The model and the capture are freed under _inferenceLock below, so
            // a frame still running can't use them halfway.
            _isAiLoopRunning = false;
            LivePreview.Clear(); // don't keep showing this model's last frame
            if (_aiLoopThread != null && _aiLoopThread != Thread.CurrentThread && _aiLoopThread.IsAlive)
                _aiLoopThread.Join(TimeSpan.FromMilliseconds(250));

            // Print final benchmarks
            PrintBenchmarks();

            // Clean up other resources
            _reusableInputs = null;
            lock (_inferenceLock)
            {
                _disposed = true;
                _captureManager.Dispose();   // DXGI objects
                if (_graphRunner != null)
                {
                    _graphRunner.Dispose(); // also disposes its session (_onnxModel)
                    _graphRunner = null;
                }
                else
                {
                    _onnxModel?.Dispose();
                }
                _onnxModel = null;
#if !WHALES_DIRECTML
                // Built in the background but not switched to yet
                _pendingTensorRt?.Dispose();
                _pendingTensorRt = null;
#endif
            }
            TensorRtBuildStartedUtc = null;
            _modeloptions?.Dispose();
            _bitmapBuffer = null;
        }
    }
    public class Prediction
    {
        public RectangleF Rectangle { get; set; }
        public float Confidence { get; set; }
        public int ClassId { get; set; } = 0;
        public string ClassName { get; set; } = "Enemy";
        public float CenterXTranslated { get; set; }
        public float CenterYTranslated { get; set; }
        public float ScreenCenterX { get; set; }  // Absolute screen position
        public float ScreenCenterY { get; set; }
        /// <summary>True when sticky aim filled in a briefly missing target from its predicted position.</summary>
        public bool IsPredicted { get; set; }
    }
}
