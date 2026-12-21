using Whales2.AILogic;
using Whales2.Other;
using Whales2.UILibrary;
using Other;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using LogLevel = Other.LogManager.LogLevel;

namespace Whales2
{
    /// <summary>
    /// Performance page: the graphics card's live readout (GpuMonitor) and FPS / model-time graphs over the last 1, 5 or
    /// 15 minutes from PerfHistory, with min / average / p95 and a CSV export. Only redrawn while the page is showing.
    /// </summary>
    public partial class MainWindow
    {
        private const string PerformancePage = "Performance";
        private const double PerfTickSeconds = PerfSeries.RebuildTickSeconds;

        private DispatcherTimer? _perfTimer, _perfScrollTimer;
        private int _perfRangeMinutes = 1;
        private int _perfDrawnMinutes;   // the range the graphs show, 0 before the first frame
        private readonly List<(Button Button, int Minutes)> _perfRangeButtons = new();
        private readonly PerfBuildBuffers _perfBuffers = new();
        private bool _perfBuilding, _perfRebuildPending;
        private long _perfLastBuild;   // the end (Stopwatch ticks) of the last graph build, 0 before the first
        private long _perfCoveredTicks;   // "oldest kept": the span the graphs show, steady between builds
        private PerfChart? _perfFpsChart, _perfTimeChart;
        private TextBlock? _perfFpsStats, _perfTimeStats, _perfRangeStart, _perfRangeStart2;
        private TextBlock? _perfGpuName, _perfGpuSub, _perfLoad, _perfLoadSub, _perfMemory, _perfMemorySub, _perfTemp, _perfTempSub;

        /// <summary>
        /// What the graphs show for one range. <paramref name="StartsLater"/>: the history was full, so it starts at the oldest
        /// frame kept. <paramref name="Newest"/>: the newest aiming frame (Stopwatch ticks), 0 if none.
        /// </summary>
        private sealed record PerfFrame(int Minutes, PerfChartData Data, List<PerfMarker> Markers, long Start, long End, bool StartsLater, long Newest);

        /// <summary>Kept between builds so a long range doesn't copy the history into new arrays each time. One build at a time.</summary>
        private sealed class PerfBuildBuffers
        {
            public readonly List<PerfSample> Samples = new();
            public float[]? Values;
        }

        private FrameworkElement BuildPerformancePage()
        {
            var root = new StackPanel { Margin = PageMargin };

            var tiles = new Grid();
            for (int i = 0; i < 7; i++)
                tiles.ColumnDefinitions.Add(new ColumnDefinition { Width = i % 2 == 1 ? new GridLength(16) : new GridLength(1, GridUnitType.Star) });
            AddTile(tiles, 0, "Graphics card", out _perfGpuName, out _perfGpuSub, "");
            _perfGpuName.FontSize = 16;
            _perfGpuName.Margin = new Thickness(0, 8, 0, 4);
            AddTile(tiles, 2, "GPU load", out _perfLoad, out _perfLoadSub, "");
            AddTile(tiles, 4, "Graphics memory", out _perfMemory, out _perfMemorySub, "");
            AddTile(tiles, 6, "Temperature", out _perfTemp, out _perfTempSub, "");
            root.Children.Add(tiles);

            // Graphs across two columns; the engine that runs the model, and the benchmark, beside them
            var columns = MakeColumns(out var wide, out _, out var side, firstSpansTwo: true);
            root.Children.Add(columns);

            var speed = new CardBuilder(this, "Detection speed",
                "Frames the model checked while aiming. Home's live view isn't counted, and longer pauses (not aiming, a still screen) leave a gap");

            var toolbar = new Grid { Margin = new Thickness(14, 4, 14, 6) };
            toolbar.ColumnDefinitions.Add(new ColumnDefinition());
            toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var ranges = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (int minutes in new[] { 1, 5, 15 })
            {
                var button = MakeButton($"{minutes} min", () => SetPerformanceRange(minutes));
                button.Height = 30;
                button.Margin = new Thickness(0, 0, 8, 0);
                _perfRangeButtons.Add((button, minutes));
                ranges.Children.Add(button);
            }
            toolbar.Children.Add(ranges);
            var export = MakeButton("Export CSV", ExportPerformanceCsv);
            export.Height = 30;
            Grid.SetColumn(export, 1);
            toolbar.Children.Add(export);
            speed.AddElement(toolbar);

            speed.AddElement(ChartBlock("Frames per second", PerfChartKind.Fps, out var fpsChart, out _perfFpsStats, out _perfRangeStart));
            speed.AddElement(ChartBlock("Model time per frame", PerfChartKind.ModelTime, out var timeChart, out _perfTimeStats, out _perfRangeStart2));
            _perfFpsChart = fpsChart;
            _perfTimeChart = timeChart;
            // One crosshair across both graphs: same insets, anchor and scale, so they line up to the pixel
            fpsChart.HoverChanged += time => timeChart.ShowLinkedHover(time);
            timeChart.HoverChanged += time => fpsChart.ShowLinkedHover(time);
            wide.Children.Add(speed.Root);

            var note = MakeSmall("FPS can't go above your monitor's refresh rate: the model only checks new screen frames. " +
                                 "Model time is how long the engine takes for one frame. Dashed lines mark model loads and engine changes. " +
                                 "Point at a graph for exact values.", 11.5);
            note.Margin = new Thickness(6, 0, 6, 14);
            wide.Children.Add(note);

            var engine = new CardBuilder(this, "Engine", "The graphics card and engine that run the model on this PC")
                .AddElement(BuildGraphicsCardRow())
                .AddElement(BuildEngineRow(), when: () => !AppInfo.IsDirectML)
                .AddElement(BuildTensorRtSetupRow(), when: () => !AppInfo.IsDirectML, simpleKey: "Set up TensorRT")
                .AddToggle("Set Up CUDA On Start", "Set up CUDA on start",
                    "Finds NVIDIA's CUDA 13 and cuDNN 9 when Whales opens: adds them to your PATH if Windows can't find them, and offers to download them if they're missing",
                    when: () => !AppInfo.IsDirectML)
                .AddToggle("GPU Capture", "Capture on the GPU",
                    "Keeps the screen picture in graphics memory: DirectX capture is resized and converted on your NVIDIA card and handed " +
                    "straight to CUDA or TensorRT, instead of going through the CPU. Used when the display runs on the same card as the model; " +
                    "the live view and saving training images still use the CPU",
                    when: () => !AppInfo.IsDirectML)
                .AddAction("Check CUDA and cuDNN", "See where they are, or set them up for your GPU", OpenCudaSetup, when: () => !AppInfo.IsDirectML)
                .AddAction("Switch build", AppInfo.IsDirectML
                        ? "You have the DirectML build. Install the CUDA build (NVIDIA cards) of the latest release instead"
                        : "You have the CUDA build. Install the DirectML build (any DirectX 12 card, no CUDA needed) of the latest release instead",
                    () => _ = SwitchBuildAsync());
            side.Children.Add(engine.Root);
            side.Children.Add(BuildBenchmarkCard());

            _perfTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(PerfTickSeconds) };
            _perfTimer.Tick += (_, _) => PerformanceTick();
            _perfScrollTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher);
            _perfScrollTimer.Tick += (_, _) => AdvancePerformanceCharts(Stopwatch.GetTimestamp());
            Activated += (_, _) => UpdatePerformanceScroll();
            Deactivated += (_, _) =>
            {
                UpdatePerformanceScroll();
                ClearPerformanceHover();
            };
            StateChanged += (_, _) => UpdatePerformanceScroll();
            DpiChanged += (_, _) => UpdatePerformanceScroll();
            SetPerformanceRange(_perfRangeMinutes);
            return MakeScrollPage(root);
        }

        private FrameworkElement ChartBlock(string title, PerfChartKind kind, out PerfChart chart, out TextBlock stats, out TextBlock rangeStart)
        {
            var block = new StackPanel { Margin = new Thickness(14, 6, 14, 8) };

            var header = new Grid { Margin = new Thickness(2, 0, 2, 6) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition());
            var name = MakeSmall(title, 12.5);
            name.Foreground = Res<Brush>("UI.Text");
            name.FontWeight = FontWeights.SemiBold;
            header.Children.Add(name);
            stats = MakeSmall("", 12);
            stats.HorizontalAlignment = HorizontalAlignment.Right;
            stats.TextWrapping = TextWrapping.NoWrap;
            stats.TextTrimming = TextTrimming.CharacterEllipsis;
            stats.Margin = new Thickness(12, 0, 0, 0);
            Grid.SetColumn(stats, 1);
            header.Children.Add(stats);
            block.Children.Add(header);

            chart = new PerfChart(kind) { Height = PerfChart.ChartHeight };
            chart.SetResourceReference(PerfChart.BorderBrushProperty, "UI.Box");
            AutomationProperties.SetName(chart, title);
            // The scroll step is one device pixel of time, so it follows the width
            chart.SizeChanged += (_, _) => UpdatePerformanceScroll();
            block.Children.Add(chart);

            var axis = new Grid { Margin = new Thickness(PerfChart.PlotLeft, 4, PerfChart.PlotRightInset, 0) };
            rangeStart = MakeSmall("", 11);
            axis.Children.Add(rangeStart);
            var now = MakeSmall("now", 11);
            now.HorizontalAlignment = HorizontalAlignment.Right;
            axis.Children.Add(now);
            block.Children.Add(axis);
            return block;
        }

        private void SetPerformanceRange(int minutes)
        {
            _perfRangeMinutes = minutes;
            foreach (var (button, m) in _perfRangeButtons)
                button.Style = Res<Style>(m == minutes ? "UI.PrimaryButton" : "UI.GhostButton");
            SetPerformanceRangeStart($"{minutes} min ago", null);
            if (_currentPage == PerformancePage) _ = RefreshPerformanceChartsAsync(requested: true);
        }

        private void SetPerformanceRangeStart(string text, string? toolTip)
        {
            foreach (var label in new[] { _perfRangeStart, _perfRangeStart2 })
            {
                if (label == null) continue;
                label.Text = text;
                label.ToolTip = toolTip;
            }
        }

        /// <summary>Starts or stops the page's refresh as it's shown or left.</summary>
        private void SetPerformanceVisible(bool visible)
        {
            if (_perfTimer == null) return;
            if (visible)
            {
                GpuMonitor.Demand();
                _perfTimer.Start();
                UpdatePerformanceScroll();
                // The kept frame goes to the right place straight away, before the requested build lands
                AdvancePerformanceCharts(Stopwatch.GetTimestamp());
                PerformanceTick(chartsNow: true);
            }
            else
            {
                _perfTimer.Stop();
                _perfScrollTimer?.Stop();
                ClearPerformanceHover();
            }
        }

        private void PerformanceTick(bool chartsNow = false)
        {
            if (_perfFpsChart == null || _perfTimeChart == null || !IsVisible || WindowState == WindowState.Minimized) return;
            GpuMonitor.Demand();
            UpdatePerformanceTiles();

            // A build reads the whole range, so only once a new bucket can't change any more
            long now = Stopwatch.GetTimestamp();
            long bucket = PerfSeries.BucketTicks(_perfRangeMinutes * 60.0, Stopwatch.Frequency);
            if (chartsNow || _perfLastBuild == 0 || PerfSeries.NeedsRebuild(_perfLastBuild, now, bucket, Stopwatch.Frequency))
                _ = RefreshPerformanceChartsAsync(requested: chartsNow);
            // Unfocused, Windows animations off or 15 min: the graphs step with this tick instead of gliding
            if (_perfScrollTimer?.IsEnabled != true) AdvancePerformanceCharts(now);
        }

        private void AdvancePerformanceCharts(long now)
        {
            _perfFpsChart?.Advance(now);
            _perfTimeChart?.Advance(now);
        }

        private void ClearPerformanceHover()
        {
            _perfFpsChart?.ClearHover();
            _perfTimeChart?.ClearHover();
        }

        /// <summary>
        /// The graphs glide one device pixel at a time only while Whales is focused, not minimised and Windows animations
        /// are on (the same rule as the whale logo and Live View), and only when a pixel takes less than the page tick.
        /// </summary>
        private void UpdatePerformanceScroll()
        {
            if (_perfScrollTimer == null || _perfFpsChart == null || _perfTimeChart == null) return;
            bool allowed = PerfChartMath.ScrollAllowed(_currentPage == PerformancePage, IsVisible, WindowState == WindowState.Minimized,
                IsActive, SystemParameters.ClientAreaAnimation);
            _perfFpsChart.AnimationsAllowed = allowed;
            _perfTimeChart.AnimationsAllowed = allowed;
            var interval = PerfChartMath.StepInterval(_perfFpsChart.PlotWidth, _perfFpsChart.RangeSeconds,
                VisualTreeHelper.GetDpi(_perfFpsChart).DpiScaleX);
            if (allowed && interval.TotalSeconds < PerfTickSeconds)
            {
                // Setting the interval restarts the timer
                if (Math.Abs((interval - _perfScrollTimer.Interval).TotalMilliseconds) > 1) _perfScrollTimer.Interval = interval;
                if (!_perfScrollTimer.IsEnabled) _perfScrollTimer.Start();
            }
            else
            {
                _perfScrollTimer.Stop();
            }
        }

        /// <summary>
        /// Reads and summarizes the range on a worker thread (15 minutes can be a few hundred thousand frames) and only
        /// draws here. One build at a time: a timer tick during one is skipped, a range change runs another right after it.
        /// </summary>
        private async Task RefreshPerformanceChartsAsync(bool requested)
        {
            if (_perfBuilding)
            {
                if (requested) _perfRebuildPending = true;
                return;
            }
            if (_perfFpsChart == null) return;
            _perfBuilding = true;
            try
            {
                do
                {
                    _perfRebuildPending = false;
                    int minutes = _perfRangeMinutes;
                    long end = Stopwatch.GetTimestamp();
                    _perfLastBuild = end;
                    var buffers = _perfBuffers;
                    var frame = await Task.Run(() => BuildPerformanceFrame(buffers, minutes, end));
                    if (_currentPage != PerformancePage) break;
                    if (minutes == _perfRangeMinutes) DrawPerformance(frame);
                } while (_perfRebuildPending);
            }
            catch (Exception ex)
            {
                LogManager.Log(LogLevel.Warning, $"Couldn't update the performance graphs: {ex.Message}");
            }
            finally
            {
                _perfBuilding = false;
            }
        }

        private static PerfFrame BuildPerformanceFrame(PerfBuildBuffers buffers, int minutes, long end)
        {
            double f = Stopwatch.Frequency;
            long start = end - (long)(minutes * 60.0 * f);
            long bucket = PerfSeries.BucketTicks(minutes * 60.0, f);
            long from = PerfSeries.CopyFrom(start, bucket, f);
            buffers.Samples.Clear();
            bool complete = PerfHistory.Frames.CopySince(from, buffers.Samples);
            // The history is full and the older part of this range was overwritten: the graphs start at the oldest frame kept
            bool startsLater = !complete && buffers.Samples.Count > 0 && buffers.Samples[0].Timestamp > start;
            if (startsLater) start = buffers.Samples[0].Timestamp;
            // Read after end, so no marker at or before end is missed
            var markers = PerfHistory.MarkersSince(from);
            var data = PerfSeries.Build(CollectionsMarshal.AsSpan(buffers.Samples), start, end, bucket, f, ref buffers.Values, markers);
            long newest = 0;
            for (int i = buffers.Samples.Count - 1; i >= 0 && newest == 0; i--)
                if (!buffers.Samples[i].PreviewOnly && buffers.Samples[i].Timestamp <= end) newest = buffers.Samples[i].Timestamp;
            return new PerfFrame(minutes, data, markers, start, end, startsLater, newest);
        }

        private void DrawPerformance(PerfFrame frame)
        {
            if (_perfFpsChart == null || _perfTimeChart == null) return;
            var data = frame.Data;
            double f = Stopwatch.Frequency;
            long bucket = data.BucketTicks;
            bool newView = frame.Minutes != _perfDrawnMinutes;
            _perfDrawnMinutes = frame.Minutes;

            long rangeTicks;
            if (frame.StartsLater)
            {
                // Whole buckets, and only updated once it drifts by two, so the graph doesn't rescale at every build
                long covered = Math.Max(bucket, (frame.End - frame.Start) / bucket * bucket);
                if (newView || _perfCoveredTicks == 0 || Math.Abs(covered - _perfCoveredTicks) >= 2 * bucket) _perfCoveredTicks = covered;
                rangeTicks = _perfCoveredTicks;
            }
            else
            {
                _perfCoveredTicks = 0;
                rangeTicks = (long)(frame.Minutes * 60.0 * f);
            }
            var window = new PerfChartWindow(rangeTicks, PerfSeries.RevealLagTicks(bucket, f));

            string waitingText = $"Measuring. The line runs about {window.RevealLagTicks / f:0} s behind, so it shows up shortly.";
            // Frames newer than the last final bucket can still become points: that's waiting, not "too short"
            string emptyText = data.Frames == 0
                ? "Nothing measured in this range yet. Aim (or switch on Always track) and this fills in."
                : HasPointFrom(data.Fps, frame.Start) || HasPointFrom(data.InferenceMs, frame.Start)
                    ? ""
                    : frame.Newest >= data.Origin
                        ? waitingText
                        : "Only short bursts of aiming in this range so far, too short to draw. Aim a little longer and the line fills in.";
            long now = Stopwatch.GetTimestamp();
            foreach (var chart in new[] { _perfFpsChart, _perfTimeChart })
            {
                chart.EmptyText = emptyText;
                chart.WaitingText = waitingText;
                chart.SetData(data, frame.Markers, window, now, newView);
            }
            if (newView) UpdatePerformanceScroll();

            _perfFpsStats!.Text = data.FpsStats is { } fps
                ? $"min {fps.Min:0}  ·  avg {fps.Average:0}  ·  p95 {fps.P95:0}  (per second)"
                : "";
            _perfTimeStats!.Text = data.InferenceStats is { } time
                ? $"min {time.Min:0.0}  ·  avg {time.Average:0.0}  ·  p95 {time.P95:0.0} ms  ({time.Count} frames)"
                : "";

            if (frame.StartsLater)
            {
                double covered = rangeTicks / f / 60;
                SetPerformanceRangeStart($"{covered:0.#} min ago (oldest kept)",
                    $"Whales keeps the last {PerfHistory.Frames.Capacity:N0} frames. At this frame rate that's about {covered:0.#} minutes, " +
                    $"so the graphs and figures cover that instead of {frame.Minutes} minutes.");
            }
            else
            {
                SetPerformanceRangeStart($"{frame.Minutes} min ago", null);
            }
        }

        private static bool HasPointFrom(PerfSeriesData series, long start) => series.Runs.Any(r => r.Length > 0 && r[^1].Time >= start);

        private void UpdatePerformanceTiles()
        {
            if (_perfGpuName == null || _perfGpuSub == null || _perfLoad == null || _perfLoadSub == null ||
                _perfMemory == null || _perfMemorySub == null || _perfTemp == null || _perfTempSub == null) return;

            bool running = FileManager.AIManager?.IsRunning == true;
            var r = GpuMonitor.Latest;
            bool fresh = r != null && (DateTime.UtcNow - r.TimeUtc).TotalSeconds < 5;

            _perfGpuName.Text = r?.Name ?? AIManager.GpuName ?? "—";
            _perfGpuName.ToolTip = _perfGpuName.Text;
            _perfGpuSub.Text = running
                ? (AIManager.GpuName != null ? $"runs the model with {AIManager.ExecutionProvider}" : $"idle: the model runs on the {AIManager.ExecutionProvider}")
                : "no model running";

            if (!fresh)
            {
                _perfLoad.Text = _perfMemory.Text = _perfTemp.Text = "—";
                _perfLoadSub.Text = r == null ? "reading…" : "";
                _perfMemorySub.Text = _perfTempSub.Text = "";
                return;
            }

            _perfLoad.Text = r!.LoadPercent is double load ? $"{load:0}%" : "—";
            _perfLoadSub.Text = r.LoadPercent != null ? $"from {r.LoadSource}" : "not available for this card";

            if (r.MemoryUsed is ulong used)
            {
                _perfMemory.Text = GpuKey.FormatMemory(used);
                _perfMemorySub.Text = (r.MemoryTotal is ulong total ? $"of {GpuKey.FormatMemory(total)}" : "used") +
                                      (r.ProcessMemory is ulong own ? $" · Whales' own use {GpuKey.FormatMemory(own)}" : "");
            }
            else
            {
                _perfMemory.Text = r.ProcessMemory is ulong own ? GpuKey.FormatMemory(own) : "—";
                _perfMemorySub.Text = r.ProcessMemory != null ? "Whales' own use" : "not available";
            }

            _perfTemp.Text = r.TemperatureC is double temp ? $"{temp:0} °C" : "—";
            _perfTempSub.Text = r.PowerWatts is double watts ? $"drawing {watts:0} W" : r.TemperatureC == null ? "not available for this card" : "";
        }

        private async void ExportPerformanceCsv()
        {
            long end = Stopwatch.GetTimestamp();
            long start = end - (long)(_perfRangeMinutes * 60.0 * Stopwatch.Frequency);
            var samples = new List<PerfSample>();
            PerfHistory.Frames.CopySince(start, samples);
            var markers = PerfHistory.MarkersSince(start);
            if (samples.Count == 0 && markers.Count == 0)
            {
                LogManager.Log(LogLevel.Info, "Nothing to export in this range yet.", true, 3000);
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export the performance history",
                Filter = "CSV file (*.csv)|*.csv",
                FileName = $"whales-performance-{DateTime.Now:yyyyMMdd-HHmmss}.csv"
            };
            if (dialog.ShowDialog(this) != true) return;

            try
            {
                string csv = await Task.Run(() => PerfSeries.ToCsv(samples, markers, start, Stopwatch.Frequency));
                await File.WriteAllTextAsync(dialog.FileName, csv);
                LogManager.Log(LogLevel.Info, $"Saved {samples.Count} frames to {System.IO.Path.GetFileName(dialog.FileName)}.", true, 3000);
            }
            catch (Exception ex)
            {
                LogManager.Log(LogLevel.Error, $"Couldn't save the CSV: {ex.Message}", true, 5000);
            }
        }
    }
}
