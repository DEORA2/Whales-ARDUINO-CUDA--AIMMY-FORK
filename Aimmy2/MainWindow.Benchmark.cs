using Whales2.AILogic;
using Whales2.Class;
using Whales2.Other;
using Whales2.UILibrary;
using Other;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RowState = Whales2.UILibrary.StepOverlay.RowState;
using BenchBadge = Whales2.UILibrary.StepOverlay.BadgeMode;
using LogLevel = Other.LogManager.LogLevel;

namespace Whales2
{
    /// <summary>
    /// Performance → Benchmark models: times every model on every engine this build has (ModelBenchmark), with the live
    /// model stopped while it runs and loaded again after, then shows the results with the fastest combination marked.
    /// </summary>
    public partial class MainWindow
    {
        private const string BenchmarkFile = "bin\\benchmarks.json";

        private StepOverlay? _benchUi;
        private StepOverlay Bench => _benchUi ??= new StepOverlay(this, () => (Panel)Content);
        private bool _benchmarkRunning;
        private CancellationTokenSource? _benchCts;

        private FrameworkElement BuildBenchmarkCard() =>
            new CardBuilder(this, "Benchmark", "Find the fastest model and engine for this PC")
                .AddAction("Benchmark models", "Times every model on every engine this build has, on your graphics card", OpenBenchmark)
                .Root;

        private static List<string> BenchmarkModels()
        {
            try
            {
                return Directory.GetFiles("bin/models", "*.onnx").OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch
            {
                return new List<string>();
            }
        }

        /// <summary>The card the benchmark runs on: the chosen one (automatic when it isn't connected), as the model would.</summary>
        private static (int DeviceId, string? Name, string? Driver) BenchmarkGpu()
        {
            if (AppInfo.IsDirectML)
            {
                var choice = DirectMLAdapter.Pick(EngineSettings.GpuKey);
                string? driver = choice.Adapter?.IsNvidia == true ? CudaSetup.DriverVersion(out _, out _) : null;
                return (choice.DeviceId, choice.Name, driver);
            }
            var (ordinal, device) = CudaDevices.Resolve(EngineSettings.GpuKey);
            return (ordinal, device?.Name, CudaSetup.DriverVersion(out _, out _));
        }

        private async void OpenBenchmark()
        {
            if (_benchmarkRunning)
            {
                Bench.Show();
                return;
            }

            var models = BenchmarkModels();
            var trt = AppInfo.IsDirectML ? null : TensorRtSetup.Check();
            var engines = ModelBenchmark.AvailableEngines(trt?.Ready == true);
            var plan = ModelBenchmark.Plan(models, engines);

            Bench.Show();
            Bench.SetBadge("ms", BenchBadge.Info);
            Bench.Title = "Benchmark models";
            Bench.ClearRows();
            Bench.SetExtra(null);
            Bench.SetBar(null);
            Bench.Footer = "";
            if (models.Count == 0)
            {
                Bench.Text = "There are no models in bin\\models yet. Add one on the Models page, then come back.";
                Bench.SetNote("", null);
                Bench.SetButtons(("Close", true, CloseBenchmark));
                return;
            }

            Bench.Text = "Finding your graphics card…";
            Bench.SetButtons(("Close", false, CloseBenchmark));
            (int DeviceId, string? Name, string? Driver) gpu;
            try
            {
                gpu = await Task.Run(BenchmarkGpu);
            }
            catch (Exception ex)
            {
                LogManager.Log(LogLevel.Warning, $"Couldn't find the graphics card for the benchmark: {ex.Message}");
                gpu = (0, null, null);
            }
            if (_benchmarkRunning || !Bench.IsOpen) return;

            Bench.Text =
                $"Times {models.Count} model{(models.Count == 1 ? "" : "s")} on {string.Join(", ", engines.Select(ModelBenchmark.EngineName))}" +
                $"{(gpu.Name != null && engines.Count > 1 ? $", on {gpu.Name}" : "")}. Each one loads, warms up and then runs for about five seconds " +
                "on a fixed picture: nothing is captured and nothing moves your mouse.\n\nThe model you have loaded stops while it runs and comes back after." +
                (engines.Contains(BenchEngine.TensorRt) ? " TensorRT's first load of each model takes a few minutes." : "") +
                (engines.Contains(BenchEngine.Cpu) ? " Big models on the CPU are slow, so each run is capped." : "");
            foreach (var (model, engine) in plan)
                Bench.AddRow(RowKey(model, engine), $"{Path.GetFileNameWithoutExtension(model)} · {ModelBenchmark.EngineName(engine)}", "", RowState.Waiting);
            bool aiming = Dictionary.toggleState["Aim Assist"];
            Bench.SetNote(aiming ? "Turn aim assist off first: the model can't aim while the benchmark runs." : "", aiming ? StepOverlay.Amber : null);
            var last = ModelBenchmark.Load(BenchmarkFile).FirstOrDefault();
            Bench.Footer = last != null ? $"Last benchmark: {last.Date:g}" : "";
            Bench.SetButtons(
                ("Start", true, () => _ = RunBenchmarkAsync(plan, trt, gpu)),
                ("Close", false, CloseBenchmark));
        }

        private static string RowKey(string model, BenchEngine engine) => $"{model}|{engine}";

        private async Task RunBenchmarkAsync(List<(string ModelPath, BenchEngine Engine)> plan, TensorRtCheck? trt,
            (int DeviceId, string? Name, string? Driver) gpu)
        {
            if (_benchmarkRunning) return;
            if (Dictionary.toggleState["Aim Assist"])
            {
                Bench.SetNote("Turn aim assist off first: the model can't aim while the benchmark runs.", StepOverlay.Amber);
                LogManager.Log(LogLevel.Warning, "Turn aim assist off before benchmarking.", true, 4000);
                return;
            }
            if (FileManager.CurrentlyLoadingModel)
            {
                LogManager.Log(LogLevel.Warning, "Wait until the model has finished loading, then start the benchmark.", true, 4000);
                return;
            }
            if (AIManager.TensorRtBuildRunning)
            {
                // A build can't be stopped halfway, and it would slow every engine the benchmark times
                Bench.SetNote("TensorRT is still optimizing a model in the background (the Engine chip shows for how long). Start the benchmark when it's done.", StepOverlay.Amber);
                LogManager.Log(LogLevel.Warning, "Wait until TensorRT has finished optimizing the model, then start the benchmark.", true, 4000);
                return;
            }

            _benchmarkRunning = true;
            _benchCts = new CancellationTokenSource();
            var token = _benchCts.Token;
            string liveModel = Dictionary.lastLoadedModel;
            bool hadModel = FileManager.AIManager != null && HasModel;
            int imageSize = int.TryParse(Dictionary.dropdownState["Image Size"]?.ToString(), out int size) ? size : 640;
            // Model clicks and engine changes wait until the live model is back
            FileManager.CurrentlyLoadingModel = true;

            Bench.SetBadge("0%", BenchBadge.Progress);
            Bench.Title = "Benchmarking";
            Bench.Text = "You can keep using Whales: hide this and it carries on. Don't start a game until it's done, the results would be lower.";
            Bench.SetNote("", null);
            Bench.SetOverall(0);
            Bench.Footer = "Stopping the loaded model…";
            Bench.SetButtons(("Hide", false, Bench.Hide), ("Cancel", false, () =>
            {
                _benchCts?.Cancel();
                Bench.Footer = "Stopping after the current step…";
            }));

            List<BenchmarkResult>? results = null;
            try
            {
                if (hadModel)
                {
                    var keys = new[] { "Constant AI Tracking", "Auto Trigger", "Show Detected Player", "Show AI Confidence", "Show Tracers" };
                    var saved = keys.ToDictionary(k => k, k => Dictionary.toggleState[k]);
                    try
                    {
                        foreach (var k in keys) Dictionary.toggleState[k] = false;
                        await Task.Delay(150);   // let the AI loop finish its frame
                        FileManager.AIManager?.Dispose();
                        FileManager.AIManager = null;
                    }
                    finally
                    {
                        foreach (var kv in saved) Dictionary.toggleState[kv.Key] = kv.Value;
                    }
                    UpdateStatus();
                }

                var settings = new BenchmarkSettings(imageSize, gpu.DeviceId, gpu.Name, trt);
                var progress = new Progress<BenchmarkProgress>(p =>
                {
                    string key = RowKey(plan[p.Index].ModelPath, p.Engine);
                    if (p.Result == null)
                    {
                        Bench.SetRow(key, RowState.Active, p.Phase);
                        Bench.Footer = $"{p.Index + 1} of {p.Total} · {Path.GetFileNameWithoutExtension(p.Model)} on {ModelBenchmark.EngineName(p.Engine)}: {p.Phase}";
                        Bench.SetOverall((p.Index + 0.2) / p.Total);
                    }
                    else
                    {
                        var r = p.Result;
                        Bench.SetRow(key, r.Status switch
                        {
                            BenchStatus.Done => RowState.Done,
                            BenchStatus.Failed or BenchStatus.TooSlow => RowState.Failed,
                            _ => RowState.Skipped
                        }, r.Status == BenchStatus.Done ? $"{r.MeanMs:0.0} ms · {r.RunsPerSecond:0} runs/s" : BenchStatusText(r));
                        Bench.SetOverall((p.Index + 1.0) / p.Total);
                    }
                });

                results = await new ModelBenchmark(settings).RunAsync(plan, progress, token);
                var run = new BenchmarkRun(DateTime.Now, AppInfo.Version, AppInfo.Build, ModelBenchmark.OrtVersion(), gpu.Name, gpu.Driver,
                    trt?.Ready == true ? trt.VersionText : null, imageSize, results);
                string? saveError = null;
                try { ModelBenchmark.Save(BenchmarkFile, run); }
                catch (Exception ex) { saveError = ex.Message; }
                ShowBenchmarkResults(run, token.IsCancellationRequested, saveError);
            }
            catch (Exception ex)
            {
                LogManager.Log(LogLevel.Error, $"Benchmark failed: {ex}");
                Bench.SetBadge("!", BenchBadge.Warning);
                Bench.Title = "The benchmark stopped";
                Bench.Text = ex.Message;
                Bench.SetBar(null);
                Bench.Footer = "";
                Bench.SetButtons(("Close", true, CloseBenchmark));
            }
            finally
            {
                _benchmarkRunning = false;
                _benchCts?.Dispose();
                _benchCts = null;
                RestoreModelAfterBenchmark(hadModel, liveModel);
                if (Bench.IsOpen && !Bench.IsShown) Bench.Show();   // show the result even if it was hidden
            }
        }

        private void RestoreModelAfterBenchmark(bool hadModel, string model)
        {
            if (!hadModel)
            {
                FileManager.CurrentlyLoadingModel = false;
                UpdateStatus();
                return;
            }
            try
            {
                // CurrentlyLoadingModel stays set until the model has started
                FileManager.AIManager = new AIManager(Path.Combine("bin/models", model));
            }
            catch (Exception ex)
            {
                FileManager.CurrentlyLoadingModel = false;
                LogManager.Log(LogLevel.Error, $"Couldn't load {model} again after the benchmark: {ex.Message}. Pick it on the Models page.", true, 6000);
            }
            UpdateStatus();
        }

        private static string BenchStatusText(BenchmarkResult r) => r.Status switch
        {
            BenchStatus.NotSupported => "Can't run: " + (r.Note ?? ""),
            BenchStatus.TooSlow => r.Note ?? "Too slow",
            BenchStatus.Cancelled => "Cancelled",
            BenchStatus.Failed => "Failed: " + (r.Note ?? ""),
            _ => ""
        };

        private void ShowBenchmarkResults(BenchmarkRun run, bool cancelled, string? saveError)
        {
            var best = BenchmarkStats.Best(run.Results);
            Bench.SetBadge(best != null ? "✓" : "!", best != null ? BenchBadge.Done : BenchBadge.Warning);
            Bench.Title = cancelled ? "Benchmark cancelled" : "Benchmark done";
            Bench.Text = best != null
                ? $"Fastest here: {Path.GetFileNameWithoutExtension(best.Model)} on {best.Engine}, {best.RunsPerSecond:0} runs a second ({best.MeanMs:0.0} ms each). " +
                  "Your detection rate in a game is also capped by your monitor's refresh rate."
                : "Nothing finished, so there's nothing to compare. The rows below say why.";
            Bench.ClearRows();
            Bench.SetExtra(BuildBenchmarkTable(run, best));
            Bench.SetBar(null);
            Bench.SetNote($"{run.Gpu ?? "Unknown graphics card"}" + (run.Driver != null ? $" · driver {run.Driver}" : "") +
                          $" · {run.Build} build · ONNX Runtime {run.OrtVersion ?? "?"} · image size {run.ImageSize}" +
                          (run.TensorRt != null ? $" · TensorRT {run.TensorRt}" : ""), null);
            Bench.Footer = saveError == null ? "Saved to bin\\benchmarks.json" : $"Couldn't save the results: {saveError}";
            Bench.SetButtons(("Run again", false, () => { Bench.SetExtra(null); OpenBenchmark(); }), ("Close", true, CloseBenchmark));
        }

        private FrameworkElement BuildBenchmarkTable(BenchmarkRun run, BenchmarkResult? best)
        {
            var grid = new Grid();
            string[] headers = { "Model", "Engine", "Load", "Mean", "p95", "Runs/s" };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 1; i < headers.Length; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            void Cell(int row, int column, string text, bool header = false, bool highlight = false, int span = 1)
            {
                var block = new TextBlock
                {
                    Text = text,
                    FontFamily = Res<FontFamily>("UIFont"),
                    FontSize = 12.5,
                    FontWeight = header || highlight ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = header ? Res<Brush>("UI.TextDim") : Res<Brush>("UI.Text"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(column == 0 ? 8 : 14, 5, column == headers.Length - 1 ? 8 : 0, 5),
                    HorizontalAlignment = column >= 2 && span == 1 ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                    ToolTip = text.Length > 24 ? text : null
                };
                if (highlight && column == headers.Length - 1) block.SetResourceReference(TextBlock.ForegroundProperty, "ThemeColor");
                Grid.SetRow(block, row);
                Grid.SetColumn(block, column);
                Grid.SetColumnSpan(block, span);
                grid.Children.Add(block);
            }

            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int c = 0; c < headers.Length; c++) Cell(0, c, headers[c], header: true);

            int row = 1;
            foreach (var r in run.Results)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                bool isBest = ReferenceEquals(r, best);
                if (isBest)
                {
                    var band = new Border { CornerRadius = new CornerRadius(6) };
                    band.SetResourceReference(Border.BackgroundProperty, "ThemeColorTransparent");
                    Grid.SetRow(band, row);
                    Grid.SetColumnSpan(band, headers.Length);
                    grid.Children.Add(band);
                }
                Cell(row, 0, Path.GetFileNameWithoutExtension(r.Model), highlight: isBest);
                Cell(row, 1, r.Engine, highlight: isBest);
                if (r.Status == BenchStatus.Done)
                {
                    Cell(row, 2, FormatMs(r.LoadMs), highlight: isBest);
                    Cell(row, 3, r.MeanMs is double mean ? $"{mean:0.0} ms" : "–", highlight: isBest);
                    Cell(row, 4, r.P95Ms is double p95 ? $"{p95:0.0} ms" : "–", highlight: isBest);
                    Cell(row, 5, r.RunsPerSecond is double rps ? $"{rps:0}" : "–", highlight: isBest);
                }
                else
                {
                    Cell(row, 2, BenchStatusText(r), span: headers.Length - 2);
                }
                row++;
            }

            return new Border
            {
                Background = Res<Brush>("UI.KeyBg"),
                BorderBrush = Res<Brush>("UI.Box"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(6, 4, 6, 4),
                Child = grid
            };
        }

        private static string FormatMs(double? ms) =>
            ms is not double value ? "–" : value >= 1000 ? $"{value / 1000:0.0} s" : $"{value:0} ms";

        private void CloseBenchmark()
        {
            if (!Bench.IsOpen) return;
            if (_benchmarkRunning) { Bench.Hide(); return; }
            Bench.SetExtra(null);
            Bench.Close();
        }
    }
}
