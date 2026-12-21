using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Whales2.Other;

namespace Whales2.AILogic
{
    internal enum BenchEngine { Cuda, CudaGraphs, TensorRt, DirectML, Cpu }

    internal enum BenchStatus { Done, Failed, NotSupported, TooSlow, Cancelled }

    /// <summary>One model on one engine. Times in milliseconds; null when the run didn't get that far.</summary>
    internal sealed record BenchmarkResult(
        string Model,
        string Engine,
        BenchStatus Status,
        string? Note,
        int ImageSize,
        double? LoadMs,
        int WarmupRuns,
        int Runs,
        double? MeanMs,
        double? P50Ms,
        double? P95Ms,
        double? MaxMs,
        double? RunsPerSecond);

    /// <summary>A whole benchmark as saved in bin\benchmarks.json.</summary>
    internal sealed record BenchmarkRun(
        DateTime Date,
        string AppVersion,
        string Build,
        string? OrtVersion,
        string? Gpu,
        string? Driver,
        string? TensorRt,
        int ImageSize,
        List<BenchmarkResult> Results);

    internal sealed record BenchmarkProgress(int Index, int Total, string Model, BenchEngine Engine, string Phase, BenchmarkResult? Result);

    /// <summary>What a benchmark runs on and how long each part may take.</summary>
    internal sealed record BenchmarkSettings(
        int ImageSize,
        int DeviceId,
        string? GpuName,
        TensorRtCheck? TensorRt,
        int MaxWarmupRuns = 20,
        double WarmupSeconds = 2,
        double TimedSeconds = 5,
        int MaxRuns = 3000,
        double RunCapSeconds = 5);

    /// <summary>Mean, median, 95th percentile, slowest run and runs per second of a list of run times.</summary>
    internal static class BenchmarkStats
    {
        public static (double Mean, double P50, double P95, double Max, double RunsPerSecond)? Summarize(IReadOnlyList<double> ms)
        {
            var valid = ms.Where(v => double.IsFinite(v) && v >= 0).OrderBy(v => v).ToArray();
            if (valid.Length == 0) return null;
            double mean = valid.Average();
            return (mean, PerfSeries.Percentile(valid, 0.5), PerfSeries.Percentile(valid, 0.95), valid[^1], mean > 0 ? 1000.0 / mean : double.PositiveInfinity);
        }

        /// <summary>The fastest finished combination (most runs per second), or null when none finished.</summary>
        public static BenchmarkResult? Best(IEnumerable<BenchmarkResult> results) =>
            results.Where(r => r.Status == BenchStatus.Done && r.RunsPerSecond is > 0)
                   .OrderByDescending(r => r.RunsPerSecond)
                   .FirstOrDefault();
    }

    /// <summary>
    /// Times every model on every engine this build has, on a fixed input, without AIManager: no screen capture, no
    /// aim loop, nothing that moves the mouse. Each combination: load time, warm-up runs, then timed runs within a time
    /// budget, each run capped. Sessions are built by <see cref="SessionFactory"/>, like the live model's.
    /// </summary>
    internal sealed class ModelBenchmark
    {
        public static string EngineName(BenchEngine engine) => engine switch
        {
            BenchEngine.Cuda => "CUDA",
            BenchEngine.CudaGraphs => "CUDA graphs",
            BenchEngine.TensorRt => "TensorRT (FP16)",
            BenchEngine.DirectML => "DirectML",
            _ => "CPU"
        };

        /// <summary>The engines of this build: GPU ones first, the CPU last (it's the slowest).</summary>
        public static List<BenchEngine> AvailableEngines(bool tensorRtReady)
        {
            var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try { foreach (var ep in OrtEnv.Instance().GetAvailableProviders()) available.Add(ep); } catch { }
            var engines = new List<BenchEngine>();
#if WHALES_DIRECTML
            if (available.Contains("DmlExecutionProvider")) engines.Add(BenchEngine.DirectML);
#else
            if (available.Contains("CUDAExecutionProvider"))
            {
                engines.Add(BenchEngine.Cuda);
                engines.Add(BenchEngine.CudaGraphs);
                if (tensorRtReady && available.Contains("TensorrtExecutionProvider")) engines.Add(BenchEngine.TensorRt);
            }
#endif
            engines.Add(BenchEngine.Cpu);
            return engines;
        }

        public static List<(string ModelPath, BenchEngine Engine)> Plan(IEnumerable<string> models, IReadOnlyList<BenchEngine> engines) =>
            models.SelectMany(m => engines.Select(e => (m, e))).ToList();

        private readonly BenchmarkSettings _settings;
        // Setting Terminate on a disposed RunOptions writes through a freed native handle, so the watchdog only
        // touches it under this lock, and it's taken out of _runOptions under the lock before it's disposed
        private readonly object _runGate = new();
        private RunOptions? _runOptions;
        private long _runStarted;           // Stopwatch ticks of the run in progress, 0 between runs
        private volatile bool _tooSlow;

        public ModelBenchmark(BenchmarkSettings settings) => _settings = settings;

        /// <summary>Runs the plan on its own thread. Cancelling stops after the current step (an engine build can't be interrupted).</summary>
        public Task<List<BenchmarkResult>> RunAsync(IReadOnlyList<(string ModelPath, BenchEngine Engine)> plan,
            IProgress<BenchmarkProgress> progress, CancellationToken ct) =>
            Task.Factory.StartNew(() =>
            {
                var results = new List<BenchmarkResult>();
                _cudnnMissing = null;
#if !WHALES_DIRECTML
                // Like a live model load: the chosen CUDA / cuDNN DLLs by full path first, so ONNX Runtime gets one
                // matching set (with no model loaded since start, nothing has done this yet). TensorRT's preload comes after.
                if (plan.Any(p => p.Engine is BenchEngine.Cuda or BenchEngine.CudaGraphs or BenchEngine.TensorRt))
                {
                    try
                    {
                        var problems = CudaSetup.PrepareForSession();
                        if (problems.Count > 0)
                            global::Other.LogManager.Log(global::Other.LogManager.LogLevel.Warning, $"Benchmark CUDA DLLs: {string.Join("; ", problems)}");
                        // ONNX Runtime tries to load cuDNN once per run and remembers a failure: don't let it try without one
                        if (CudaSetup.Check().Missing.Any(d => CudaSetup.CudnnDlls.Contains(d, StringComparer.OrdinalIgnoreCase)))
                            _cudnnMissing = "cuDNN 9 for CUDA 13 isn't set up";
                    }
                    catch (Exception ex)
                    {
                        global::Other.LogManager.Log(global::Other.LogManager.LogLevel.Warning, $"Benchmark CUDA DLLs couldn't be prepared: {ex.Message}");
                    }
                }
#endif
                // Stops a run that takes too long, and the run in progress when cancelled
                using var watchdog = new Timer(_ =>
                {
                    long started = Interlocked.Read(ref _runStarted);
                    bool overCap = started != 0 && Stopwatch.GetElapsedTime(started).TotalSeconds > _settings.RunCapSeconds;
                    if (overCap) _tooSlow = true;
                    if (!overCap && !ct.IsCancellationRequested) return;
                    lock (_runGate)
                    {
                        if (_runOptions is { } options)
                        {
                            try { options.Terminate = true; } catch { }
                        }
                    }
                }, null, 250, 250);

                for (int i = 0; i < plan.Count; i++)
                {
                    var (modelPath, engine) = plan[i];
                    string model = Path.GetFileName(modelPath);
                    if (ct.IsCancellationRequested)
                    {
                        var skipped = Result(model, engine, BenchStatus.Cancelled, "Cancelled");
                        results.Add(skipped);
                        progress.Report(new(i, plan.Count, model, engine, "Cancelled", skipped));
                        continue;
                    }
                    void Phase(string text) => progress.Report(new(i, plan.Count, model, engine, text, null));
                    var result = RunOne(modelPath, engine, Phase, ct);
                    results.Add(result);
                    progress.Report(new(i, plan.Count, model, engine, "Done", result));
                }
                return results;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);   // cancelling marks the rest, it doesn't throw

        /// <summary>Set when the run starts without a CUDA 13 cuDNN: the CUDA rows then say so instead of running.</summary>
        private string? _cudnnMissing;

        private BenchmarkResult Result(string model, BenchEngine engine, BenchStatus status, string? note, int imageSize = 0, double? loadMs = null) =>
            new(model, EngineName(engine), status, note, imageSize, loadMs, 0, 0, null, null, null, null, null);

        /// <summary>
        /// Like a live load, a model exported at opset 22-24 runs from its opset 21 copy when its layers are the same there
        /// (see OnnxOpset). A row that fails from the copy is tried once as exported (the live load is what sets a bad
        /// copy aside). TensorRT rows aren't tried twice: a second engine build would take minutes.
        /// </summary>
        private BenchmarkResult RunOne(string modelPath, BenchEngine engine, Action<string> phase, CancellationToken ct)
        {
            var sessionModel = OnnxOpset.ForSession(modelPath);
            var result = RunOne(modelPath, sessionModel, engine, phase, ct);
            if (!sessionModel.Relabelled || result.Status != BenchStatus.Failed || engine == BenchEngine.TensorRt ||
                ct.IsCancellationRequested) return result;
            var asExported = RunOne(modelPath, sessionModel with { Path = modelPath, Relabelled = false }, engine, phase, ct);
            return asExported.Status == BenchStatus.Done ? asExported : result;
        }

        private BenchmarkResult RunOne(string modelPath, OnnxOpset.SessionModel sessionModel, BenchEngine engine, Action<string> phase, CancellationToken ct)
        {
            string model = Path.GetFileName(modelPath);
            string sessionPath = sessionModel.Path;
            InferenceSession? session = null;
            CudaGraphRunner? graph = null;
            RunOptions? runOptionsToDispose = null;
            _tooSlow = false;
            try
            {
                phase("Loading");
                var (inputName, dims) = SessionFactory.ReadInput(sessionPath);
                if (dims.Length != 4)
                    return Result(model, engine, BenchStatus.NotSupported, $"Input {string.Join("x", dims)} isn't an image input");
                if (dims[2] > 0 && dims[3] > 0 && dims[2] != dims[3])
                    return Result(model, engine, BenchStatus.NotSupported, "Only square inputs are supported");
                int size = dims[2] > 0 ? dims[2] : _settings.ImageSize;

                var load = Stopwatch.StartNew();
                switch (engine)
                {
                    case BenchEngine.Cpu:
                        {
                            using var options = SessionFactory.CreateSessionOptions(onCpu: true);
                            SessionFactory.SetCpuThreads(options, onCpu: true);
                            options.AppendExecutionProvider_CPU();
                            session = new InferenceSession(sessionPath, options);
                            break;
                        }
#if WHALES_DIRECTML
                    case BenchEngine.DirectML:
                        {
                            using var options = SessionFactory.CreateSessionOptions();
                            SessionFactory.SetCpuThreads(options, onCpu: false);
                            options.AppendExecutionProvider_DML(_settings.DeviceId);
                            session = new InferenceSession(sessionPath, options);
                            break;
                        }
#else
                    case BenchEngine.Cuda or BenchEngine.CudaGraphs or BenchEngine.TensorRt when _cudnnMissing != null:
                        return Result(model, engine, BenchStatus.NotSupported, _cudnnMissing, size);
                    case BenchEngine.Cuda:
                        {
                            using var options = SessionFactory.CreateSessionOptions();
                            SessionFactory.SetCpuThreads(options, onCpu: false);
                            SessionFactory.AppendCuda(options, _settings.DeviceId);
                            session = new InferenceSession(sessionPath, options);
                            break;
                        }
                    case BenchEngine.CudaGraphs:
                        {
                            graph = CudaGraphRunner.TryCreate(sessionPath, size, SessionFactory.CudaOptions(_settings.DeviceId),
                                SessionFactory.CreateSessionOptions, out string? reason, _settings.DeviceId);
                            if (graph == null)
                                return Result(model, engine, BenchStatus.NotSupported, reason == null ? "CUDA graphs can't run it" : Explained(reason, engine, model), size);
                            break;
                        }
                    case BenchEngine.TensorRt:
                        {
                            var trt = _settings.TensorRt;
                            if (trt is not { Ready: true })
                                return Result(model, engine, BenchStatus.NotSupported, "TensorRT isn't set up", size);
                            var problems = TensorRtSetup.PrepareForSession(trt);
                            if (problems.Count > 0) Debug.WriteLine($"TensorRT DLLs: {string.Join("; ", problems)}");
                            string cache = TensorRtCacheFolder(sessionModel, size, trt);
                            phase(TensorRtSetup.HasEngine(cache) ? "Loading the TensorRT engine" : "Optimizing for TensorRT (first load only)");
                            using var options = SessionFactory.CreateSessionOptions();
                            SessionFactory.SetCpuThreads(options, onCpu: false);
                            SessionFactory.AppendTensorRtThenCuda(options,
                                SessionFactory.TensorRtOptions(_settings.DeviceId, cache, TimingCacheFolder(trt),
                                    SessionFactory.ProfileShape(inputName, dims, size)),
                                _settings.DeviceId);
                            session = new InferenceSession(sessionPath, options);
                            break;
                        }
#endif
                    default:
                        return Result(model, engine, BenchStatus.NotSupported, "Not in this build");
                }
                load.Stop();
                double loadMs = load.Elapsed.TotalMilliseconds;

                if (ct.IsCancellationRequested) return Result(model, engine, BenchStatus.Cancelled, "Cancelled", size, loadMs);

                // The same picture every run: a fixed pattern (the speed of these models doesn't depend on what's in it)
                var tensor = new DenseTensor<float>(new[] { 1, 3, size, size });
                FillPattern(tensor.Buffer.Span, size);
                if (graph != null) tensor.Buffer.Span.CopyTo(graph.Input);

                var runOptions = runOptionsToDispose = new RunOptions();
                lock (_runGate) _runOptions = runOptions;
                var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(session?.InputNames[0] ?? inputName, tensor) };
                var outputs = session != null ? new[] { session.OutputNames[0] } : Array.Empty<string>();

                void RunOnce()
                {
                    Interlocked.Exchange(ref _runStarted, Stopwatch.GetTimestamp());
                    try
                    {
                        if (graph != null) graph.Run();
                        else using (session!.Run(inputs, outputs, runOptions)) { }
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _runStarted, 0);
                    }
                }

                phase("Warming up");
                int warmup = 0;
                var warm = Stopwatch.StartNew();
                while (warmup < _settings.MaxWarmupRuns && warm.Elapsed.TotalSeconds < _settings.WarmupSeconds)
                {
                    if (ct.IsCancellationRequested) return Result(model, engine, BenchStatus.Cancelled, "Cancelled", size, loadMs);
                    RunOnce();
                    warmup++;
                    if (_tooSlow) break;
                }
                if (_tooSlow)
                    return Result(model, engine, BenchStatus.TooSlow, $"A run took over {_settings.RunCapSeconds:0} s", size, loadMs) with { WarmupRuns = warmup };

                phase("Timing");
                var times = new List<double>();
                var timed = Stopwatch.StartNew();
                while (times.Count < _settings.MaxRuns && (timed.Elapsed.TotalSeconds < _settings.TimedSeconds || times.Count < 3))
                {
                    if (ct.IsCancellationRequested) break;
                    long start = Stopwatch.GetTimestamp();
                    RunOnce();
                    times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    if (_tooSlow) break;
                }

                var stats = BenchmarkStats.Summarize(times);
                var status = _tooSlow ? BenchStatus.TooSlow : ct.IsCancellationRequested ? BenchStatus.Cancelled : BenchStatus.Done;
                string? note = status switch
                {
                    BenchStatus.TooSlow => $"A run took over {_settings.RunCapSeconds:0} s",
                    BenchStatus.Cancelled => "Cancelled",
                    _ => null
                };
                return new BenchmarkResult(model, EngineName(engine), status, note, size, loadMs, warmup, times.Count,
                    stats?.Mean, stats?.P50, stats?.P95, stats?.Max, stats?.RunsPerSecond);
            }
            catch (Exception ex)
            {
                var status = _tooSlow ? BenchStatus.TooSlow : ct.IsCancellationRequested ? BenchStatus.Cancelled : BenchStatus.Failed;
                return Result(model, engine, status, status == BenchStatus.Failed ? Explained(ex.Message, engine, model) : status == BenchStatus.TooSlow ? $"A run took over {_settings.RunCapSeconds:0} s" : "Cancelled");
            }
            finally
            {
                lock (_runGate) _runOptions = null;
                runOptionsToDispose?.Dispose();
                if (graph != null) graph.Dispose();   // also disposes its session
                else session?.Dispose();
            }
        }

        /// <summary>An engine's error as a short plain reason for the table and the saved file; the whole text, scrubbed of
        /// the PC name and user folders, goes to the log.</summary>
        private static string Explained(string raw, BenchEngine engine, string model)
        {
            string name = EngineName(engine);
            global::Other.LogManager.Log(global::Other.LogManager.LogLevel.Warning, $"Benchmark: {model} on {name}: {EngineErrorText.Scrub(raw)}");
            return EngineErrorText.Explain(raw, name);
        }

        /// <summary>The same folder a live load uses (keyed on the model as exported, tagged when it runs as an opset copy).</summary>
        private string TensorRtCacheFolder(OnnxOpset.SessionModel sessionModel, int size, TensorRtCheck trt)
        {
            var (file, tag) = sessionModel.EngineCacheKey;
            string folder = Path.Combine(TensorRtSetup.CacheRoot, SessionFactory.EngineCacheFolderName(file.Name, file.Length, file.LastWriteTimeUtc,
                size, _settings.GpuName ?? $"cuda{_settings.DeviceId}", trt.CacheId, (OrtVersion() ?? "") + tag));
            Directory.CreateDirectory(folder);
            return folder;
        }

        internal static string TimingCacheFolder(TensorRtCheck trt)
        {
            string folder = Path.Combine(TensorRtSetup.CacheRoot, "timing-" + trt.CacheId);
            Directory.CreateDirectory(folder);
            return folder;
        }

        internal static string? OrtVersion()
        {
            try { return OrtEnv.Instance().GetVersionString(); } catch { return null; }
        }

        /// <summary>A fixed, deterministic picture in the model's 0..1 planar RGB format.</summary>
        internal static void FillPattern(Span<float> input, int size)
        {
            int plane = size * size;
            for (int c = 0; c < 3; c++)
                for (int i = 0; i < plane; i++)
                    input[c * plane + i] = ((i % size) * 7 + (i / size) * 13 + c * 29) % 256 / 255f;
        }

        #region Saving

        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        /// <summary>Adds a run to the file (newest first, the last <paramref name="keep"/> runs kept).</summary>
        public static void Save(string path, BenchmarkRun run, int keep = 20)
        {
            var runs = new List<BenchmarkRun>();
            try
            {
                if (File.Exists(path))
                {
                    var file = JsonSerializer.Deserialize<BenchmarkFile>(File.ReadAllText(path), Json);
                    if (file?.Runs != null) runs.AddRange(file.Runs);
                }
            }
            catch
            {
                // An unreadable file is replaced
            }
            runs.Insert(0, run);
            if (runs.Count > keep) runs.RemoveRange(keep, runs.Count - keep);
            runs = runs.Select(CleanNotes).ToList();

            string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new BenchmarkFile(runs), Json));
            File.Move(temp, path, overwrite: true);
        }

        public static List<BenchmarkRun> Load(string path)
        {
            try
            {
                var runs = File.Exists(path) ? JsonSerializer.Deserialize<BenchmarkFile>(File.ReadAllText(path), Json)?.Runs : null;
                return runs?.Select(CleanNotes).ToList() ?? new();
            }
            catch { return new(); }
        }

        /// <summary>The run with every note in plain words and nothing personal in it (files saved by earlier versions kept
        /// ONNX Runtime's raw errors, PC name included).</summary>
        internal static BenchmarkRun CleanNotes(BenchmarkRun run) => run with
        {
            Results = (run.Results ?? new()).Select(r => r.Note is { Length: > 0 } note && r.Status is BenchStatus.Failed or BenchStatus.NotSupported
                ? r with { Note = EngineErrorText.Explain(note, r.Engine) }
                : r).ToList()
        };

        private sealed record BenchmarkFile(List<BenchmarkRun> Runs);

        #endregion
    }
}
