using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Whales2.AILogic;

namespace Whales2.UILibrary
{
    internal enum PerfChartKind { Fps, ModelTime }

    /// <summary>The time span the plot shows, and how far behind now it draws (only buckets that won't change).</summary>
    internal readonly record struct PerfChartWindow(long RangeTicks, long RevealLagTicks);

    /// <summary>
    /// One Performance graph, drawn in layers: grid, the series (scrolled by one transform write, in whole device pixels so
    /// the line never shimmers), the write head and the hover readout. Positions come from the "now" the owner passes in,
    /// never from the clock, so offscreen renders are deterministic. UI thread only.
    /// </summary>
    internal sealed class PerfChart : FrameworkElement
    {
        public const double ChartHeight = 154, PlotLeft = 48, LabelRight = 40, PlotTop = 16, PlotRightInset = 12,
                            PlotBottomInset = 10, LeftFade = 14, MarkerDotY = 8, CornerRadius = 8, LineWidth = 1.5;

        /// <summary>Re-anchor the geometry before WPF's single-precision composition starts to round it (ulp ~0.002 DIP here).</summary>
        private const double ReanchorDip = 20_000;
        /// <summary>On the order of the app's 160–280 ms page and card motions.</summary>
        private const double AxisEaseSeconds = 0.3;
        private const int EaseFrameMs = 33;
        private const double MinPlotWidth = 120;
        private const double MarkerMergeDip = 4, MarkerHoverDip = 6, MarkerLineTop = 13;
        private const double SnapReachBuckets = 0.75;
        private const int MaxMarkerTexts = 3;

        private static readonly Color PanelColor = Color.FromRgb(0x0E, 0x13, 0x17);
        private static readonly Color DefaultAccent = Color.FromRgb(0xD7, 0x26, 0x4B);
        private static readonly Brush PanelBrush = Frozen(new SolidColorBrush(PanelColor));
        private static readonly Brush GridBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)));
        private static readonly Brush BaselineBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x29, 0xFF, 0xFF, 0xFF)));
        private static readonly Brush DimTextBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x8D, 0x99, 0xA3)));
        private static readonly Brush ValueTextBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xE8, 0xEE, 0xF1)));
        private static readonly Brush MarkerTextBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xC3, 0xCD, 0xD3)));
        private static readonly Brush MarkerLineBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x4D, 0xC3, 0xCD, 0xD3)));
        private static readonly Brush MarkerDotBrush = Frozen(new SolidColorBrush(Color.FromArgb(0xB3, 0xC3, 0xCD, 0xD3)));
        private static readonly Brush CrosshairBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x47, 0xFF, 0xFF, 0xFF)));
        private static readonly Brush ReadoutBrush = Frozen(new SolidColorBrush(Color.FromArgb(0xF2, 0x12, 0x17, 0x1A)));
        private static readonly Brush ReadoutBorderBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x2A, 0x34, 0x3A)));
        private static readonly Brush FadeBrush = Frozen(new LinearGradientBrush(PanelColor, Color.FromArgb(0, PanelColor.R, PanelColor.G, PanelColor.B), 0));
        private static readonly FontFamily UiFont = new("Segoe UI Variable Text, Segoe UI");
        private static readonly Typeface UiFace = new(UiFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private static readonly Typeface UiFaceSemiBold = new(UiFont, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(nameof(Accent), typeof(Brush), typeof(PerfChart),
            new PropertyMetadata(Frozen(new SolidColorBrush(DefaultAccent)), (d, _) => ((PerfChart)d).OnAccentChanged()));

        public static readonly DependencyProperty BorderBrushProperty = DependencyProperty.Register(nameof(BorderBrush), typeof(Brush), typeof(PerfChart),
            new PropertyMetadata(Frozen(new SolidColorBrush(Color.FromRgb(0x2A, 0x34, 0x3A))), (d, _) => ((PerfChart)d).RenderGrid()));

        private enum HoverKind { None, Point, Marker, Gap }

        private readonly record struct HoverKey(HoverKind Kind, long Id, double Scroll, double Top, double Reveal);

        /// <summary>One run in DIP for the current displayed top: phantom end knots at ±half a bucket, then the real points.</summary>
        private sealed class RunShape
        {
            public RunShape(PerfPoint[] points, double[] x, double[] y, double[] m)
            {
                Points = points;
                X = x;
                Y = y;
                M = m;
            }

            public readonly PerfPoint[] Points;
            public readonly double[] X, Y, M;
            public double[]? YLow, MLow, YHigh, MHigh;
        }

        private sealed record MarkerGroup(double X, long Time, List<string> Texts);

        private readonly PerfChartKind _kind;
        private readonly string _unit;
        private readonly VisualCollection _children;
        private readonly DrawingVisual _grid = new(), _series = new(), _fade = new(), _head = new(), _hover = new();
        private readonly ContainerVisual _plot = new();
        private readonly TranslateTransform _scroll = new();
        private readonly List<RunShape> _runs = new();
        private readonly List<MarkerGroup> _markerGroups = new();

        private PerfChartData? _data;
        private IReadOnlyList<PerfMarker> _markers = Array.Empty<PerfMarker>();
        private PerfChartWindow _window;
        private long _anchor, _lastNow, _revealTime;
        private bool _anchored, _visible, _waiting;
        private double _revealX = PlotLeft;

        private ChartAxis? _axis, _fadingAxis;
        private double _displayTop = 1, _easeFrom, _easeProgress = 1;
        private long _easeStart;
        private bool _easing;
        private DispatcherTimer? _easeTimer;

        private Brush _accentBrush = Brushes.Transparent, _fillBrush = Brushes.Transparent, _bandBrush = Brushes.Transparent, _haloBrush = Brushes.Transparent;
        private Pen? _linePen;

        private double? _hoverX;
        private long? _linkedTime, _raised;
        private HoverKey? _hoverKey;

        private string _emptyText = "", _waitingText = "";
        private bool _animationsAllowed;
        private DpiScale? _dpiOverride;

        public PerfChart(PerfChartKind kind)
        {
            _kind = kind;
            _unit = kind == PerfChartKind.Fps ? "fps" : "ms";
            _children = new VisualCollection(this) { _grid, _plot, _head, _hover };
            _plot.Children.Add(_series);
            _plot.Children.Add(_fade);
            _series.Transform = _scroll;

            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            ClipToBounds = true;
            Focusable = false;
            SetResourceReference(AccentProperty, "ThemeColor");
            OnAccentChanged();
            Unloaded += (_, _) => StopEase();
        }

        public Brush Accent
        {
            get => (Brush)GetValue(AccentProperty);
            set => SetValue(AccentProperty, value);
        }

        public Brush BorderBrush
        {
            get => (Brush)GetValue(BorderBrushProperty);
            set => SetValue(BorderBrushProperty, value);
        }

        /// <summary>Drawn centred in the plot instead of anything else ("" = none).</summary>
        public string EmptyText
        {
            get => _emptyText;
            set
            {
                if (value == _emptyText) return;
                _emptyText = value;
                RenderGrid();
            }
        }

        /// <summary>Shown while points exist but none has come out from behind the reveal edge yet.</summary>
        public string WaitingText
        {
            get => _waitingText;
            set
            {
                if (value == _waitingText) return;
                _waitingText = value;
                if (_waiting) RenderGrid();
            }
        }

        /// <summary>Set by the owner from <see cref="PerfChartMath.ScrollAllowed"/>; without it an axis change is set directly.</summary>
        public bool AnimationsAllowed
        {
            get => _animationsAllowed;
            set
            {
                _animationsAllowed = value;
                if (!value && _easing)
                {
                    StopEase();
                    RenderAll();
                }
            }
        }

        public double PlotWidth => Math.Max(0, PlotRight - PlotLeft);

        public double RangeSeconds => _window.RangeTicks / (double)Stopwatch.Frequency;

        /// <summary>Stopwatch time under the mouse (the snapped point or marker), null when the mouse leaves.</summary>
        public event Action<long?>? HoverChanged;

        internal DpiScale? DpiOverride
        {
            get => _dpiOverride;
            set
            {
                _dpiOverride = value;
                OnDisplayChanged();
            }
        }

        /// <summary>Only the axis ease reads it.</summary>
        internal Func<long> Clock { get; set; } = Stopwatch.GetTimestamp;

        internal double DisplayTop => _displayTop;
        internal double RevealX => _revealX;
        internal int RunCount => Series?.Runs.Count ?? 0;
        internal string ShownText => _emptyText.Length > 0 ? _emptyText : _waiting ? _waitingText : "";
        /// <summary>The readout's lines as drawn ("" when no readout).</summary>
        internal string HoverText { get; private set; } = "";

        private PerfSeriesData? Series => _data == null ? null : _kind == PerfChartKind.Fps ? _data.Fps : _data.InferenceMs;
        private double PlotRight => RenderSize.Width - PlotRightInset;
        private double PlotBottom => RenderSize.Height - PlotBottomInset;
        private double PlotHeight => Math.Max(1, PlotBottom - PlotTop);
        private double K => _window.RangeTicks > 0 ? PlotWidth / _window.RangeTicks : 0;
        private bool Drawable => _data != null && PlotWidth >= MinPlotWidth && K > 0;
        private DpiScale Dpi => _dpiOverride ?? VisualTreeHelper.GetDpi(this);

        private double SeriesX(long time) => PlotRight + (time - _anchor) * K;
        private double ScreenX(long time) => SeriesX(time) + _scroll.X;
        private double ValueY(double value) => PlotBottom - value / _displayTop * PlotHeight;

        #region Data and motion

        /// <summary>
        /// Shows a new build. <paramref name="newView"/> (a range change or the first data) resets the anchor, sets the axis
        /// directly and clears the hover. Final buckets come out bit-identical, so the swap can't be seen.
        /// </summary>
        public void SetData(PerfChartData data, IReadOnlyList<PerfMarker> markers, PerfChartWindow window, long now, bool newView)
        {
            _data = data;
            _markers = markers;
            _window = window;
            if (newView || !_anchored)
            {
                _anchor = data.Origin;
                _anchored = true;
                StopEase();
                _axis = null;
                ClearHoverState(raise: true);
            }
            else if (K > 0 && (data.Origin - _anchor) * K > ReanchorDip)
            {
                _anchor = data.Origin;
            }
            Update(now, force: true);
        }

        /// <summary>A scroll step; returns at once when nothing moved.</summary>
        public void Advance(long now) => Update(now, force: false);

        private void Update(long now, bool force)
        {
            _lastNow = now;
            var series = Series;
            if (!Drawable || series == null)
            {
                if (force) RenderAll();
                return;
            }
            var data = _data!;
            double s = Dpi.DpiScaleX, k = K;
            long b = data.BucketTicks, lag = _window.RevealLagTicks;

            double scroll = -PerfChartMath.SnapToDevice((now - _anchor) * k, s);
            bool moved = scroll != _scroll.X;
            if (moved) _scroll.X = scroll;

            _revealTime = Math.Min(now - lag, data.FinalUntil);
            double reveal = Math.Min(PlotRight - lag * k, SeriesX(data.FinalUntil) + scroll);
            reveal = Math.Clamp(PerfChartMath.SnapToDevice(reveal, s), PlotLeft, PlotRight);
            bool revealMoved = reveal != _revealX || _plot.Clip == null;
            if (revealMoved || force)
            {
                _revealX = reveal;
                _plot.Clip = Frozen(new RectangleGeometry(new Rect(PlotLeft, 0, Math.Max(0, reveal - PlotLeft), PlotBottom + 2)));
            }

            // Only final points on screen set the scale: it reacts when a peak scrolls in or out, never at a data swap
            long left = now - _window.RangeTicks;
            bool visible = AnyVisible(series, left, _revealTime, b);
            bool axisChanged = false;
            if (!visible)
            {
                if (_axis != null)
                {
                    StopEase();
                    _axis = null;
                    axisChanged = true;
                }
            }
            else
            {
                double peak = PerfChartMath.VisiblePeak(series, left - b, Math.Min(_revealTime + b, data.FinalUntil));
                if (_axis is not ChartAxis current)
                {
                    if (peak <= 0) peak = PerfChartMath.VisiblePeak(series, left - b, _revealTime + b);
                    if (peak > 0)
                    {
                        SetAxis(PerfChartMath.AxisFor(peak), ease: false);
                        axisChanged = true;
                    }
                }
                else
                {
                    var next = PerfChartMath.NextAxis(current, peak);
                    if (next != current)
                    {
                        SetAxis(next, ease: _animationsAllowed);
                        axisChanged = true;
                    }
                }
            }
            if (_easing)
            {
                StepEase();
                axisChanged = true;
            }

            // Waiting means a run is still behind the reveal edge. With nothing visible, every run is either wholly past the
            // left edge (scrolled out, not coming back) or wholly behind the reveal edge (coming)
            bool waiting = !visible && series.Runs.Any(r => r.Length > 0 && r[^1].Time + b / 2 >= left);
            bool textChanged = waiting != _waiting || visible != _visible;
            _waiting = waiting;
            _visible = visible;

            if (axisChanged || textChanged || force) RenderGrid();
            if (axisChanged || force) RenderSeries();
            if (axisChanged || moved || revealMoved || force)
            {
                RenderHead();
                RefreshHover(force);
            }
        }

        private static bool AnyVisible(PerfSeriesData series, long left, long revealTime, long bucket)
        {
            foreach (var run in series.Runs)
                if (run.Length > 0 && run[0].Time - bucket / 2 <= revealTime && run[^1].Time + bucket / 2 >= left)
                    return true;
            return false;
        }

        #endregion

        #region Axis

        private void SetAxis(ChartAxis next, bool ease)
        {
            if (ease && _axis != null)
            {
                if (!_easing) _fadingAxis = _axis;
                _axis = next;
                _easeFrom = _displayTop;
                _easeStart = Clock();
                _easeProgress = 0;
                _easing = true;
                if (_easeTimer == null)
                {
                    _easeTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher) { Interval = TimeSpan.FromMilliseconds(EaseFrameMs) };
                    _easeTimer.Tick += (_, _) => EaseFrame();
                }
                _easeTimer.Start();
            }
            else
            {
                StopEase();
                _axis = next;
                _displayTop = next.Top;
            }
        }

        private void StepEase()
        {
            if (_axis is not ChartAxis target) return;
            double u = (Clock() - _easeStart) / (double)Stopwatch.Frequency / AxisEaseSeconds;
            if (u >= 1)
            {
                StopEase();
                return;
            }
            _easeProgress = PerfChartMath.EaseOutCubic(u);
            _displayTop = _easeFrom + (target.Top - _easeFrom) * _easeProgress;
        }

        private void StopEase()
        {
            _easing = false;
            _easeTimer?.Stop();
            _fadingAxis = null;
            _easeProgress = 1;
            if (_axis is ChartAxis axis) _displayTop = axis.Top;
        }

        private void EaseFrame()
        {
            if (!_easing)
            {
                _easeTimer?.Stop();
                return;
            }
            StepEase();
            RenderGrid();
            RenderSeries();
            RenderHead();
            RefreshHover(force: true);
        }

        #endregion

        #region Rendering

        protected override int VisualChildrenCount => _children.Count;

        protected override Visual GetVisualChild(int index) => _children[index];

        /// <summary>Only a transparent surface, so the mouse is seen over empty parts too; everything else is in the layers.</summary>
        protected override void OnRender(DrawingContext dc) => dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            OnDisplayChanged();
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            OnDisplayChanged();
        }

        /// <summary>Size or DPI: everything again from the data already here (no rebuild); the anchor stays.</summary>
        private void OnDisplayChanged()
        {
            BuildAccentBrushes();
            RenderFade();
            if (_data != null) Update(_lastNow, force: true);
            else RenderAll();
        }

        private void RenderAll()
        {
            RenderGrid();
            RenderSeries();
            RenderHead();
            RefreshHover(force: true);
        }

        private void OnAccentChanged()
        {
            BuildAccentBrushes();
            RenderSeries();
            RenderHead();
            RefreshHover(force: true);
        }

        private void BuildAccentBrushes()
        {
            var c = (Accent as SolidColorBrush)?.Color ?? DefaultAccent;
            var (r, g, b) = PerfChartMath.ContrastSafe((c.R, c.G, c.B), (PanelColor.R, PanelColor.G, PanelColor.B));
            var accent = Color.FromRgb(r, g, b);
            _accentBrush = Frozen(new SolidColorBrush(accent));
            var pen = new Pen(_accentBrush, LineWidth) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            _linePen = pen;
            _fillBrush = Frozen(new LinearGradientBrush(Color.FromArgb(0x40, r, g, b), Color.FromArgb(0x00, r, g, b),
                new Point(0, PlotTop), new Point(0, Math.Max(PlotTop + 1, PlotBottom))) { MappingMode = BrushMappingMode.Absolute });
            _bandBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x29, r, g, b)));
            _haloBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x38, r, g, b)));
        }

        private void RenderGrid()
        {
            using var dc = _grid.RenderOpen();
            double w = RenderSize.Width, h = RenderSize.Height;
            if (w <= 0 || h <= 0) return;
            var dpi = Dpi;
            double hx = 1 / dpi.DpiScaleX, hy = 1 / dpi.DpiScaleY;
            dc.PushGuidelineSet(Guidelines(new[] { hx, w }, new[] { hy, h }));
            dc.DrawRoundedRectangle(PanelBrush, FrozenPen(OwnCopy(BorderBrush), hx), new Rect(hx / 2, hy / 2, Math.Max(0, w - hx), Math.Max(0, h - hy)),
                CornerRadius, CornerRadius);
            dc.Pop();
            if (!GridShown) return;

            DrawGridLines(dc, PlotRight, labels: true);
            string text = ShownText;
            if (text.Length > 0)
            {
                double max = Math.Min(PlotWidth - 60, 440);
                var ft = Text(text, 12, DimTextBrush, UiFace, dpi.PixelsPerDip);
                ft.MaxTextWidth = Math.Max(1, max);
                ft.TextAlignment = TextAlignment.Center;
                dc.DrawText(ft, new Point(PlotLeft + (PlotWidth - max) / 2, Math.Round(PlotTop + (PlotHeight - ft.Height) / 2)));
            }
            RenderFade();
        }

        private bool GridShown => PlotWidth >= MinPlotWidth && RenderSize.Height >= PlotTop + PlotBottomInset + 20;

        /// <summary>Gridlines and baseline from PlotLeft to <paramref name="right"/>, positioned by the displayed top, with their labels if asked.</summary>
        private void DrawGridLines(DrawingContext dc, double right, bool labels)
        {
            var dpi = Dpi;
            double hy = 1 / dpi.DpiScaleY;
            var gridPen = FrozenPen(GridBrush, hy);
            bool labelled = _axis != null && _visible && _emptyText.Length == 0;
            if (labelled)
            {
                var target = _axis!.Value;
                foreach (var (value, alpha, top) in GridValues(target, _fadingAxis, _easeProgress))
                {
                    if (value / _displayTop > 1 + 1e-6) continue;   // outside the plot during an ease
                    double y = RowCenter(ValueY(value), hy);
                    if (alpha < 1) dc.PushOpacity(alpha);
                    if (value > 0) HLine(dc, gridPen, PlotLeft, right, y, hy);
                    if (labels) DrawAxisLabel(dc, value, top, y, dpi.PixelsPerDip);
                    if (alpha < 1) dc.Pop();
                }
            }
            else
            {
                for (int i = 1; i <= 3; i++)
                {
                    double y = RowCenter(PlotBottom - PlotHeight * i / 3, hy);
                    HLine(dc, gridPen, PlotLeft, right, y, hy);
                }
            }
            double baseline = RowCenter(PlotBottom, hy);
            HLine(dc, FrozenPen(BaselineBrush, hy), PlotLeft, right, baseline, hy);
            if (labelled && labels) DrawAxisLabel(dc, 0, false, baseline, dpi.PixelsPerDip);
        }

        /// <summary>
        /// The target's gridlines and, during an ease, the old ones fading out (values in both stay solid). The old set fades
        /// quadratically, so labels that move through the new ones are already faint halfway.
        /// </summary>
        private static List<(double Value, double Alpha, bool Top)> GridValues(ChartAxis target, ChartAxis? fading, double progress)
        {
            var list = new List<(double, double, bool)>();
            var targetValues = Steps(target);
            var fadingValues = fading is ChartAxis f ? Steps(f) : new List<double>();
            foreach (double v in targetValues)
                list.Add((v, fadingValues.Any(o => Same(o, v)) || fading == null ? 1 : progress, Same(v, target.Top)));
            if (fading is ChartAxis old)
                foreach (double v in fadingValues)
                    if (!targetValues.Any(t => Same(t, v))) list.Add((v, (1 - progress) * (1 - progress), Same(v, old.Top)));
            return list;
        }

        private static List<double> Steps(ChartAxis axis)
        {
            var values = new List<double>();
            int count = (int)Math.Round(axis.Top / axis.Step);
            for (int i = 1; i <= Math.Min(count, 10); i++) values.Add(Math.Round(axis.Step * i, 10));
            return values;
        }

        private static bool Same(double a, double b) => Math.Abs(a - b) <= 1e-9 * Math.Max(1, Math.Abs(b));

        private void DrawAxisLabel(DrawingContext dc, double value, bool top, double y, double pixelsPerDip)
        {
            string label = PerfChartMath.AxisLabel(value);
            var ft = Text(top ? $"{label} {_unit}" : label, 10.5, DimTextBrush, UiFace, pixelsPerDip);
            if (top && ft.Width > LabelRight - 4) ft = Text(label, 10.5, DimTextBrush, UiFace, pixelsPerDip);
            dc.DrawText(ft, new Point(LabelRight - ft.Width, Math.Round(y - ft.Height / 2)));
        }

        /// <summary>Data sliding out on the left fades into the panel; the gridlines are drawn again on top so only the data fades.</summary>
        private void RenderFade()
        {
            using var dc = _fade.RenderOpen();
            if (RenderSize.Height <= 0 || !GridShown) return;
            dc.DrawRectangle(FadeBrush, null, new Rect(PlotLeft, 0, LeftFade, Math.Max(0, PlotBottom + 2)));
            DrawGridLines(dc, PlotLeft + LeftFade, labels: false);
        }

        /// <summary>The curve, its fill or band and the markers, in series coordinates (the scroll transform moves them).</summary>
        private void RenderSeries()
        {
            _runs.Clear();
            _markerGroups.Clear();
            using var dc = _series.RenderOpen();
            var series = Series;
            if (!Drawable || series == null || _linePen == null) return;

            long half = _data!.BucketTicks / 2;
            bool band = series.HasBand;
            foreach (var run in series.Runs)
            {
                if (run.Length == 0) continue;
                int n = run.Length + 2;
                var x = new double[n];
                var y = new double[n];
                var low = band ? new double[n] : null;
                var high = band ? new double[n] : null;
                for (int i = 0; i < n; i++)
                {
                    var p = run[Math.Clamp(i - 1, 0, run.Length - 1)];
                    long t = i == 0 ? p.Time - half : i == n - 1 ? p.Time + half : p.Time;
                    x[i] = SeriesX(t);
                    y[i] = ValueY(p.Value);
                    if (band)
                    {
                        low![i] = ValueY(p.Low);
                        high![i] = ValueY(p.High);
                    }
                }
                var shape = new RunShape(run, x, y, Tangents(x, y));
                if (band)
                {
                    shape.YLow = low;
                    shape.MLow = Tangents(x, low!);
                    shape.YHigh = high;
                    shape.MHigh = Tangents(x, high!);
                }
                _runs.Add(shape);
            }

            if (_runs.Count > 0)
            {
                var area = new StreamGeometry();
                using (var g = area.Open())
                {
                    foreach (var r in _runs)
                    {
                        if (band)
                        {
                            g.BeginFigure(new Point(r.X[0], r.YHigh![0]), true, true);
                            AddCurve(g, r.X, r.YHigh, r.MHigh!, forward: true);
                            g.LineTo(new Point(r.X[^1], r.YLow![^1]), false, false);
                            AddCurve(g, r.X, r.YLow, r.MLow!, forward: false);
                        }
                        else
                        {
                            g.BeginFigure(new Point(r.X[0], PlotBottom), true, true);
                            g.LineTo(new Point(r.X[0], r.Y[0]), false, false);
                            AddCurve(g, r.X, r.Y, r.M, forward: true);
                            g.LineTo(new Point(r.X[^1], PlotBottom), false, false);
                        }
                    }
                }
                area.Freeze();
                dc.DrawGeometry(band ? _bandBrush : _fillBrush, null, area);

                var line = new StreamGeometry();
                using (var g = line.Open())
                {
                    foreach (var r in _runs)
                    {
                        g.BeginFigure(new Point(r.X[0], r.Y[0]), false, false);
                        AddCurve(g, r.X, r.Y, r.M, forward: true);
                    }
                }
                line.Freeze();
                dc.DrawGeometry(null, _linePen, line);
            }
            DrawMarkers(dc);
        }

        private static double[] Tangents(double[] x, double[] y)
        {
            var m = new double[x.Length];
            PerfChartMath.MonotoneTangents(x, y, m);
            return m;
        }

        /// <summary>Bézier segments with control points at x-thirds (so x is linear in t and ValueAt needs no root solving).</summary>
        private static void AddCurve(StreamGeometryContext g, double[] x, double[] y, double[] m, bool forward)
        {
            int n = x.Length;
            if (forward)
            {
                for (int i = 0; i < n - 1; i++)
                {
                    double h = x[i + 1] - x[i];
                    g.BezierTo(new Point(x[i] + h / 3, y[i] + m[i] * h / 3), new Point(x[i + 1] - h / 3, y[i + 1] - m[i + 1] * h / 3),
                        new Point(x[i + 1], y[i + 1]), true, true);
                }
            }
            else
            {
                for (int i = n - 1; i > 0; i--)
                {
                    double h = x[i] - x[i - 1];
                    g.BezierTo(new Point(x[i] - h / 3, y[i] - m[i] * h / 3), new Point(x[i - 1] + h / 3, y[i - 1] + m[i - 1] * h / 3),
                        new Point(x[i - 1], y[i - 1]), true, true);
                }
            }
        }

        private void DrawMarkers(DrawingContext dc)
        {
            foreach (var marker in _markers.OrderBy(m => m.Timestamp))
            {
                double x = SeriesX(marker.Timestamp);
                if (_markerGroups.Count > 0 && x - _markerGroups[^1].X < MarkerMergeDip)
                    _markerGroups[^1].Texts.Add(marker.Text);
                else
                    _markerGroups.Add(new MarkerGroup(x, marker.Timestamp, new List<string> { marker.Text }));
            }
            if (_markerGroups.Count == 0) return;
            var dpi = Dpi;
            double hx = 1 / dpi.DpiScaleX;
            var pen = new Pen(MarkerLineBrush, hx) { DashStyle = new DashStyle(new[] { 4.0, 4.0 }, 0) };
            pen.Freeze();
            foreach (var group in _markerGroups)
            {
                double x = ColumnCenter(group.X, hx);
                VLine(dc, pen, x, MarkerLineTop, PlotBottom, hx);
                dc.DrawEllipse(PanelBrush, null, new Point(x, MarkerDotY), 4.5, 4.5);
                dc.DrawEllipse(MarkerDotBrush, null, new Point(x, MarkerDotY), 3, 3);
            }
        }

        /// <summary>The write head: where the curve comes out from behind the reveal edge, while a run covers it.</summary>
        private void RenderHead()
        {
            using var dc = _head.RenderOpen();
            if (!Drawable || !_visible) return;
            double xs = _revealX - _scroll.X;
            foreach (var r in _runs)
            {
                if (xs < r.X[0] || xs > r.X[^1]) continue;
                double y = PerfChartMath.ValueAt(r.X, r.Y, r.M, xs);
                if (!double.IsFinite(y)) return;
                var c = new Point(_revealX, y);
                dc.DrawEllipse(_haloBrush, null, c, 7, 7);
                dc.DrawEllipse(_accentBrush, null, c, 3, 3);
                return;
            }
        }

        #endregion

        #region Hover

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            HoverAt(e.GetPosition(this).X);
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            ClearHover();
        }

        internal void HoverAt(double x)
        {
            _hoverX = x;
            _linkedTime = null;
            UpdateHover(force: false);
        }

        public void ClearHover() => ClearHoverState(raise: true);

        /// <summary>The crosshair for a time the other graph is pointing at (null clears it).</summary>
        public void ShowLinkedHover(long? time)
        {
            if (_hoverX != null) return;
            _linkedTime = time;
            RenderLinked();
        }

        private void ClearHoverState(bool raise)
        {
            _hoverX = null;
            _linkedTime = null;
            _hoverKey = null;
            HoverText = "";
            ClearValue(CursorProperty);
            using (_hover.RenderOpen()) { }
            if (raise && _raised != null)
            {
                _raised = null;
                HoverChanged?.Invoke(null);
            }
        }

        private void RefreshHover(bool force)
        {
            if (_hoverX != null) UpdateHover(force);
            else if (_linkedTime != null) RenderLinked();
        }

        private void UpdateHover(bool force)
        {
            if (_hoverX is not double mx) return;
            var dpi = Dpi;
            var (kind, x, time, point, marker) = Snap(mx);
            long id = kind switch
            {
                HoverKind.Point => point!.Value.Point.Time,
                HoverKind.Marker => marker!.Time,
                HoverKind.Gap => (long)Math.Round(mx * dpi.DpiScaleX),
                _ => 0
            };
            var key = new HoverKey(kind, id, _scroll.X, _displayTop, _revealX);
            if (!force && key == _hoverKey) return;
            _hoverKey = key;

            HoverText = "";
            using (var dc = _hover.RenderOpen())
            {
                if (kind != HoverKind.None)
                {
                    double hx = 1 / dpi.DpiScaleX;
                    DrawCrosshair(dc, x, hx);
                    var lines = new List<(string Text, int Style)>();
                    double? dotY = null;
                    if (marker != null)
                    {
                        dc.DrawEllipse(PanelBrush, null, new Point(ColumnCenter(marker.X + _scroll.X, hx), MarkerDotY), 5.5, 5.5);
                        dc.DrawEllipse(MarkerTextBrush, null, new Point(ColumnCenter(marker.X + _scroll.X, hx), MarkerDotY), 4, 4);
                        foreach (string text in marker.Texts.Take(MaxMarkerTexts)) lines.Add((text, 2));
                        if (marker.Texts.Count > MaxMarkerTexts) lines.Add(($"+{marker.Texts.Count - MaxMarkerTexts} more", 2));
                    }
                    if (point is { } p)
                    {
                        double py = p.Run.Y[p.Index + 1];
                        if (marker == null) dotY = py;
                        DrawDot(dc, ScreenX(p.Point.Time), py);
                        AddValueLines(lines, p.Point, full: true);
                    }
                    else if (kind == HoverKind.Gap)
                    {
                        lines.Add(("nothing measured", 0));
                    }
                    lines.Add((PerfChartMath.FormatAgo((_lastNow - time) / (double)Stopwatch.Frequency), 1));
                    DrawReadout(dc, x, dotY, lines, dpi);
                }
            }

            if (marker != null) Cursor = Cursors.Help;
            else ClearValue(CursorProperty);

            long? raise = kind == HoverKind.None ? null : time;
            if (raise != _raised)
            {
                _raised = raise;
                HoverChanged?.Invoke(raise);
            }
        }

        private void RenderLinked()
        {
            HoverText = "";
            using var dc = _hover.RenderOpen();
            if (_linkedTime is not long t || !Drawable || _data == null) return;
            double x = ScreenX(t);
            if (x < PlotLeft || x > _revealX + 2) return;
            var dpi = Dpi;
            DrawCrosshair(dc, x, 1 / dpi.DpiScaleX);
            var lines = new List<(string Text, int Style)>();
            double? dotY = null;
            if (NearestPoint(t, (long)(SnapReachBuckets * _data.BucketTicks)) is { } p)
            {
                dotY = p.Run.Y[p.Index + 1];
                DrawDot(dc, ScreenX(p.Point.Time), dotY.Value);
                AddValueLines(lines, p.Point, full: false);
            }
            else
            {
                lines.Add(("nothing measured", 0));
            }
            DrawReadout(dc, x, dotY, lines, dpi);
        }

        /// <summary>What the mouse is on: a marker (within 6 DIP), else the nearest real point within 0.75 bucket, else a gap.</summary>
        private (HoverKind Kind, double X, long Time, (PerfPoint Point, RunShape Run, int Index)? Point, MarkerGroup? Marker) Snap(double mx)
        {
            var series = Series;
            if (!Drawable || series == null || series.Runs.Count == 0 || _data == null || mx < PlotLeft || mx > _revealX + 2)
                return (HoverKind.None, 0, 0, null, null);
            long reach = (long)(SnapReachBuckets * _data.BucketTicks);

            MarkerGroup? marker = null;
            double best = MarkerHoverDip;
            foreach (var group in _markerGroups)
            {
                double gx = group.X + _scroll.X;
                if (gx < PlotLeft || gx > _revealX + 0.5) continue;
                double d = Math.Abs(gx - mx);
                if (d <= best)
                {
                    best = d;
                    marker = group;
                }
            }
            if (marker != null)
                return (HoverKind.Marker, marker.X + _scroll.X, marker.Time, NearestPoint(marker.Time, reach), marker);

            long time = _anchor + (long)Math.Round((mx - PlotRight - _scroll.X) / K);
            if (NearestPoint(time, reach) is { } p)
                return (HoverKind.Point, ScreenX(p.Point.Time), p.Point.Time, p, null);
            return (HoverKind.Gap, mx, time, null, null);
        }

        /// <summary>The revealed real point (phantoms excluded) nearest to <paramref name="time"/> within <paramref name="reach"/>.</summary>
        private (PerfPoint Point, RunShape Run, int Index)? NearestPoint(long time, long reach)
        {
            (PerfPoint, RunShape, int)? found = null;
            long bestDistance = long.MaxValue;
            foreach (var r in _runs)
            {
                var points = r.Points;
                if (points[^1].Time < time - reach || points[0].Time > time + reach) continue;
                int lo = 0, hi = points.Length - 1;
                while (lo < hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (points[mid].Time < time) lo = mid + 1; else hi = mid;
                }
                for (int j = Math.Max(0, lo - 1); j <= Math.Min(points.Length - 1, lo); j++)
                {
                    long d = Math.Abs(points[j].Time - time);
                    double x = r.X[j + 1] + _scroll.X;
                    if (d > reach || d >= bestDistance || x > _revealX + 0.5 || x < PlotLeft - 0.5) continue;
                    bestDistance = d;
                    found = (points[j], r, j);
                }
            }
            return found;
        }

        private void AddValueLines(List<(string Text, int Style)> lines, PerfPoint p, bool full)
        {
            if (_kind == PerfChartKind.Fps)
            {
                lines.Add(($"{p.Value:0} fps", 0));
                return;
            }
            lines.Add((p.Value >= 100 ? $"{p.Value:0} ms typical" : $"{p.Value:0.0} ms typical", 0));
            if (full) lines.Add(($"half of frames {p.Low:0.0} to {p.High:0.0} ms", 1));
        }

        private void DrawCrosshair(DrawingContext dc, double x, double hx)
        {
            double cx = ColumnCenter(x, hx);
            VLine(dc, FrozenPen(CrosshairBrush, hx), cx, PlotTop, PlotBottom, hx);
        }

        private void DrawDot(DrawingContext dc, double x, double y)
        {
            dc.DrawEllipse(PanelBrush, null, new Point(x, y), 5.5, 5.5);
            dc.DrawEllipse(_accentBrush, null, new Point(x, y), 3.5, 3.5);
        }

        /// <summary>Box 10 DIP right of the crosshair (left if it would cross the reveal edge), top-aligned unless the dot is behind it.</summary>
        private void DrawReadout(DrawingContext dc, double crossX, double? dotY, List<(string Text, int Style)> lines, DpiScale dpi)
        {
            HoverText = string.Join("\n", lines.Select(l => l.Text));
            if (lines.Count == 0) return;
            var texts = new List<FormattedText>(lines.Count);
            foreach (var (text, style) in lines)
            {
                var ft = style switch
                {
                    0 => Text(text, 12, ValueTextBrush, UiFaceSemiBold, dpi.PixelsPerDip),
                    1 => Text(text, 11, DimTextBrush, UiFace, dpi.PixelsPerDip),
                    _ => Text(text, 11, MarkerTextBrush, UiFace, dpi.PixelsPerDip)
                };
                if (style == 2)
                {
                    ft.MaxTextWidth = 240;
                    ft.MaxLineCount = 2;
                    ft.Trimming = TextTrimming.CharacterEllipsis;
                }
                texts.Add(ft);
            }
            double width = Math.Ceiling(texts.Max(t => t.WidthIncludingTrailingWhitespace)) + 16;
            double height = Math.Ceiling(texts.Sum(t => t.Height) + (texts.Count - 1)) + 10;

            double x = crossX + 10;
            if (x + width > _revealX) x = crossX - 10 - width;
            x = Math.Clamp(x, 2, Math.Max(2, RenderSize.Width - 2 - width));
            double y = PlotTop + 4;
            if (dotY is double dy && dy >= y - 6 && dy <= y + height + 6) y = PlotBottom - 4 - height;
            y = Math.Max(2, y);
            double sx = dpi.DpiScaleX, sy = dpi.DpiScaleY;
            x = Math.Round(x * sx) / sx;
            y = Math.Round(y * sy) / sy;

            double hx = 1 / sx;
            dc.PushGuidelineSet(Guidelines(new[] { x + hx, x + width }, new[] { y + hx, y + height }));
            dc.DrawRoundedRectangle(ReadoutBrush, FrozenPen(ReadoutBorderBrush, hx), new Rect(x + hx / 2, y + hx / 2, width - hx, height - hx), 6, 6);
            dc.Pop();
            double ty = y + 5;
            foreach (var t in texts)
            {
                dc.DrawText(t, new Point(x + 8, ty));
                ty += t.Height + 1;
            }
        }

        #endregion

        #region Helpers

        /// <summary>The middle of the device row at <paramref name="y"/>, so a one-device-pixel line covers exactly that row.</summary>
        private static double RowCenter(double y, double hair) => Math.Round(y / hair) * hair + hair / 2;

        private static double ColumnCenter(double x, double hair) => Math.Floor(x / hair) * hair + hair / 2;

        /// <summary>
        /// One-device-pixel lines. The guideline on the line's edge snaps it to the device grid even when the element itself
        /// sits at a fractional pixel (the window doesn't round its layout), so it never smears over two rows.
        /// </summary>
        private static void HLine(DrawingContext dc, Pen pen, double x0, double x1, double y, double hair)
        {
            dc.PushGuidelineSet(Guidelines(null, new[] { y + hair / 2 }));
            dc.DrawLine(pen, new Point(x0, y), new Point(x1, y));
            dc.Pop();
        }

        private static void VLine(DrawingContext dc, Pen pen, double x, double y0, double y1, double hair)
        {
            dc.PushGuidelineSet(Guidelines(new[] { x + hair / 2 }, null));
            dc.DrawLine(pen, new Point(x, y0), new Point(x, y1));
            dc.Pop();
        }

        private static GuidelineSet Guidelines(double[]? x, double[]? y) => Frozen(new GuidelineSet(x, y));

        private static FormattedText Text(string text, double size, Brush brush, Typeface face, double pixelsPerDip) =>
            new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, size, brush, null, TextFormattingMode.Display, pixelsPerDip);

        /// <summary>
        /// A frozen brush to draw with. Freezing a pen freezes its brush, so a shared app resource (UI.Box) is copied first:
        /// freezing it would stop anyone else changing it, and an animated one can't be frozen at all.
        /// </summary>
        private static Brush? OwnCopy(Brush? brush) => brush == null || brush.IsFrozen ? brush : Frozen(brush.CloneCurrentValue());

        private static Pen FrozenPen(Brush? brush, double thickness)
        {
            var pen = new Pen(brush, thickness);
            pen.Freeze();
            return pen;
        }

        private static T Frozen<T>(T freezable) where T : Freezable
        {
            freezable.Freeze();
            return freezable;
        }

        #endregion
    }
}
