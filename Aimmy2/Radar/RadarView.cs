using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Whales2.Radar
{
    /// <summary>The radar's colours. "Whales" follows the app's theme colour; the others are fixed looks.</summary>
    internal sealed record RadarPalette(string Name, Color Background, Color Ring, Color Accent, Color Step, Color Shot, Color Sound)
    {
        public static readonly string[] Names = { "Whales", "Sonar", "Amber", "Ice", "Crimson", "Mono" };

        public static RadarPalette For(string? name, Color theme) => name switch
        {
            "Sonar" => new("Sonar", C("#04140C"), C("#3DDC84"), C("#3DDC84"), C("#FFD166"), C("#FF4D5E"), C("#7CF5B6")),
            "Amber" => new("Amber", C("#140C02"), C("#FFB03B"), C("#FFB03B"), C("#FFE08A"), C("#FF5A3C"), C("#FFC96B")),
            "Ice" => new("Ice", C("#03111A"), C("#4FC3F7"), C("#4FC3F7"), C("#B3E5FC"), C("#FF6B81"), C("#80DEEA")),
            "Crimson" => new("Crimson", C("#14050A"), C("#FF4D5E"), C("#FF4D5E"), C("#FFB03B"), C("#FFFFFF"), C("#FF8A96")),
            "Mono" => new("Mono", C("#0C0C0C"), C("#D0D0D0"), C("#FFFFFF"), C("#BDBDBD"), C("#FFFFFF"), C("#9E9E9E")),
            _ => new("Whales", C("#0B0F12"), theme, theme, C("#FFB03B"), C("#FF4D5E"), Lighten(theme, 0.35)),
        };

        public Color ColorOf(SoundKind kind) => kind switch { SoundKind.Shot => Shot, SoundKind.Step => Step, _ => Sound };

        private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
        private static Color Lighten(Color c, double t) =>
            Color.FromRgb((byte)(c.R + (255 - c.R) * t), (byte)(c.G + (255 - c.G) * t), (byte)(c.B + (255 - c.B) * t));
    }

    /// <summary>How the radar is drawn (Style tab).</summary>
    internal sealed record RadarStyle(RadarPalette Palette, bool Sweep, bool Labels, bool Trails, double BlipScale, double FadeSeconds,
        int Rings, double BackgroundOpacity);

    /// <summary>
    /// The radar: you in the middle facing up, sounds as blips around you (closer to the middle = louder). Two layers of
    /// DrawingVisuals: the grid (redrawn on resize or a style change) and the live layer (sweep and blips, every tick).
    /// One instance per place it's shown (page, pop-out, overlay), all fed the same blips.
    /// </summary>
    internal sealed class RadarView : FrameworkElement
    {
        private readonly DrawingVisual _grid = new(), _live = new();
        private readonly VisualCollection _children;
        private RadarStyle _style = new(RadarPalette.For("Whales", Colors.CadetBlue), true, true, true, 1, 2.5, 3, 1);
        private bool _frontBackKnown = true;
        // The last Render call, redrawn on a resize or DPI change (no timer runs while the radar is off)
        private IReadOnlyList<Blip> _lastBlips = Array.Empty<Blip>();
        private string? _lastMessage;
        private static readonly Typeface Face = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        /// <summary>Smaller text and no tick labels (the in-game overlay).</summary>
        public bool Compact { get; init; }

        public RadarView()
        {
            _children = new VisualCollection(this) { _grid, _live };
            IsHitTestVisible = false;
            SnapsToDevicePixels = true;
        }

        public void SetStyle(RadarStyle style, bool frontBackKnown)
        {
            if (style == _style && frontBackKnown == _frontBackKnown) return;
            _style = style;
            _frontBackKnown = frontBackKnown;
            DrawGrid();
        }

        protected override int VisualChildrenCount => _children.Count;
        protected override Visual GetVisualChild(int index) => _children[index];
        protected override Size MeasureOverride(Size available) =>
            new(double.IsInfinity(available.Width) ? 300 : available.Width, double.IsInfinity(available.Height) ? 300 : available.Height);
        protected override void OnRenderSizeChanged(SizeChangedInfo info)
        {
            base.OnRenderSizeChanged(info);
            DrawGrid();
            Render(_lastBlips, System.Diagnostics.Stopwatch.GetTimestamp(), _lastMessage);
        }
        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            DrawGrid();
            Render(_lastBlips, System.Diagnostics.Stopwatch.GetTimestamp(), _lastMessage);
        }

        private (Point Center, double Radius) Geometry()
        {
            double side = Math.Min(ActualWidth, ActualHeight);
            double pad = Compact ? 2 : 6;
            return (new Point(ActualWidth / 2, ActualHeight / 2), Math.Max(10, side / 2 - pad));
        }

        private static Point At(Point c, double azimuth, double r)
        {
            double a = azimuth * Math.PI / 180;
            return new Point(c.X + Math.Sin(a) * r, c.Y - Math.Cos(a) * r);
        }

        private static Brush Solid(Color c, double alpha)
        {
            var b = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(alpha * 255, 0, 255), c.R, c.G, c.B));
            b.Freeze();
            return b;
        }

        private static Pen Line(Color c, double alpha, double width, bool dashed = false)
        {
            var p = new Pen(Solid(c, alpha), width);
            if (dashed) p.DashStyle = new DashStyle(new double[] { 2, 4 }, 0);
            p.Freeze();
            return p;
        }

        private void Text(DrawingContext dc, string text, Point centre, double size, Color color, double alpha)
        {
            var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, size, Solid(color, alpha),
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(ft, new Point(centre.X - ft.Width / 2, centre.Y - ft.Height / 2));
        }

        /// <summary>The disc, rings, ticks and labels.</summary>
        private void DrawGrid()
        {
            if (ActualWidth < 4 || ActualHeight < 4) return;
            var (c, r) = Geometry();
            var p = _style.Palette;
            using var dc = _grid.RenderOpen();

            byte alpha = (byte)Math.Clamp(255 * _style.BackgroundOpacity, 0, 255);
            var inner = Mix(p.Background, p.Ring, 0.10);
            var disc = new RadialGradientBrush(Color.FromArgb(alpha, inner.R, inner.G, inner.B), Color.FromArgb(alpha, p.Background.R, p.Background.G, p.Background.B));
            disc.Freeze();
            dc.DrawEllipse(disc, Line(p.Ring, 0.85, Compact ? 1.5 : 2), c, r, r);

            int rings = Math.Clamp(_style.Rings, 1, 6);
            for (int i = 1; i < rings; i++)
            {
                double rr = r * i / rings;
                dc.DrawEllipse(null, Line(p.Ring, 0.28, 1), c, rr, rr);
            }
            // Spokes every 45 degrees, ticks every 15
            for (int a = 0; a < 360; a += 45) dc.DrawLine(Line(p.Ring, a % 90 == 0 ? 0.22 : 0.12, 1, a % 90 != 0), At(c, a, r * 0.12), At(c, a, r));
            if (!Compact)
                for (int a = 0; a < 360; a += 15)
                    dc.DrawLine(Line(p.Ring, 0.55, a % 90 == 0 ? 2 : 1), At(c, a, r - (a % 45 == 0 ? 9 : 5)), At(c, a, r));

            if (!_frontBackKnown)
            {
                // Stereo: the back half can't be told from the front; shade it
                var half = new StreamGeometry();
                using (var g = half.Open())
                {
                    g.BeginFigure(At(c, 90, r), true, true);
                    g.ArcTo(At(c, -90, r), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
                }
                half.Freeze();
                dc.DrawGeometry(Solid(Colors.Black, 0.35), null, half);
                if (!Compact) Text(dc, "BEHIND UNKNOWN (STEREO)", At(c, 180, r * 0.55), Math.Max(8, r * 0.055), p.Ring, 0.55);
            }

            double label = Compact ? Math.Max(7, r * 0.09) : Math.Max(9, r * 0.06);
            Text(dc, "FRONT", At(c, 0, r - label * 1.9), label, p.Accent, 0.9);
            if (!Compact)
            {
                Text(dc, "L", At(c, -90, r - label * 1.6), label, p.Ring, 0.7);
                Text(dc, "R", At(c, 90, r - label * 1.6), label, p.Ring, 0.7);
                if (_frontBackKnown) Text(dc, "BEHIND", At(c, 180, r - label * 1.9), label, p.Ring, 0.6);
            }
        }

        /// <summary>The sweep, the blips and you in the middle. <paramref name="message"/> shows in the middle (off, no signal).</summary>
        public void Render(IReadOnlyList<Blip> blips, long now, string? message = null)
        {
            _lastBlips = blips;
            _lastMessage = message;
            if (ActualWidth < 4 || ActualHeight < 4) return;
            var (c, r) = Geometry();
            var p = _style.Palette;
            double seconds = now / (double)System.Diagnostics.Stopwatch.Frequency;
            using var dc = _live.RenderOpen();

            if (_style.Sweep && message == null)
            {
                // A 40-degree wedge fading out behind a bright leading edge, one turn every 3 s
                double lead = seconds * 120 % 360;
                const int slices = 14;
                for (int i = 0; i < slices; i++)
                {
                    double a0 = lead - 40 + i * 40.0 / slices, a1 = a0 + 40.0 / slices + 0.4;
                    var wedge = new StreamGeometry();
                    using (var g = wedge.Open())
                    {
                        g.BeginFigure(c, true, true);
                        g.LineTo(At(c, a0, r), false, false);
                        g.ArcTo(At(c, a1, r), new Size(r, r), 0, false, SweepDirection.Clockwise, false, false);
                    }
                    wedge.Freeze();
                    dc.DrawGeometry(Solid(p.Accent, 0.16 * (i + 1) / slices), null, wedge);
                }
                dc.DrawLine(Line(p.Accent, 0.55, 1.2), c, At(c, lead, r));
            }

            double scale = Math.Max(0.4, _style.BlipScale) * Math.Max(0.6, r / 220);
            foreach (var b in blips)
            {
                double age = b.AgeSeconds(now);
                double life = 1 - age / Math.Max(0.1, _style.FadeSeconds);
                if (life <= 0) continue;
                double alpha = Math.Pow(life, 1.4);
                var color = p.ColorOf(b.Kind);
                double dist = r * (0.16 + 0.80 * Math.Clamp(b.Distance, 0, 1));
                var at = At(c, b.Azimuth, dist);
                double size = (b.Kind == SoundKind.Shot ? 7.5 : b.Kind == SoundKind.Step ? 5 : 6) * scale * (1 + 0.45 * (1 - b.Distance));

                if (_style.Trails)
                    for (int i = 0; i < b.Trail.Count; i++)
                    {
                        var (ta, td) = b.Trail[i];
                        double ft = (i + 1.0) / (b.Trail.Count + 1);
                        var tp = At(c, ta, r * (0.16 + 0.80 * Math.Clamp(td, 0, 1)));
                        dc.DrawEllipse(Solid(color, alpha * 0.35 * ft), null, tp, size * 0.45, size * 0.45);
                    }

                // Glow, ping ring while new, then the dot
                dc.DrawEllipse(Solid(color, alpha * 0.22), null, at, size * 2.3, size * 2.3);
                double born = b.SinceBornSeconds(now);
                if (born < 0.7)
                {
                    double k = born / 0.7;
                    dc.DrawEllipse(null, Line(color, 0.9 * (1 - k), 1.6), at, size * (1.2 + 4 * k), size * (1.2 + 4 * k));
                }
                dc.DrawEllipse(Solid(color, alpha), Line(Colors.Black, alpha * 0.45, 1), at, size, size);

                if (_style.Labels && !Compact)
                {
                    string label = b.Kind switch { SoundKind.Shot => "SHOT", SoundKind.Step => "STEP", _ => "SOUND" };
                    if (b.Count > 1) label += $" ×{b.Count}";
                    Text(dc, label, new Point(at.X, at.Y - size - 9), Math.Max(8, r * 0.045), color, alpha * 0.95);
                }
            }

            // You: a small arrow pointing where you face
            double you = Math.Max(5, r * 0.045);
            var arrow = new StreamGeometry();
            using (var g = arrow.Open())
            {
                g.BeginFigure(new Point(c.X, c.Y - you * 1.4), true, true);
                g.LineTo(new Point(c.X + you, c.Y + you), true, false);
                g.LineTo(new Point(c.X, c.Y + you * 0.45), true, false);
                g.LineTo(new Point(c.X - you, c.Y + you), true, false);
            }
            arrow.Freeze();
            dc.DrawGeometry(Solid(p.Accent, 0.95), Line(Colors.Black, 0.6, 1), arrow);

            if (message != null && !Compact)
                Text(dc, message, new Point(c.X, c.Y + r * 0.32), Math.Max(10, r * 0.055), Color.FromRgb(0xC3, 0xCD, 0xD3), 0.85);
        }

        private static Color Mix(Color a, Color b, double t) =>
            Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }

    /// <summary>
    /// The input level: RMS as a bar, the peak as a tick, and the noise floor as a marker, on a -80..0 dBFS scale. Sounds
    /// whose peak stays left of the marker are ignored, so the floor goes just right of the bar while the game is quiet.
    /// </summary>
    internal sealed class RadarLevelBar : FrameworkElement
    {
        public const double MinDb = -90;
        private double _rms = -120, _peak = -120, _floor = -75, _close = double.NaN, _range = 28;
        private Color _accent = Colors.CadetBlue;
        private static readonly Brush Track = Frozen(Color.FromRgb(0x1A, 0x21, 0x25));
        private static readonly Brush PeakBrush = Frozen(Color.FromRgb(0xE8, 0xEE, 0xF1));
        private static readonly Pen FloorPen = FrozenPen(Color.FromRgb(0xFF, 0xB0, 0x3B), 2);
        private static readonly Pen ClosePen = FrozenPen(Color.FromRgb(0x3D, 0xDC, 0x84), 2);
        private static readonly Brush Band = Frozen(Color.FromArgb(0x30, 0x3D, 0xDC, 0x84));

        /// <param name="closeDb">The level that counts as close (NaN: not known); the band from it down by
        /// <paramref name="rangeDb"/> is where sounds go from close to far.</param>
        public void Set(double rmsDb, double peakDb, double floorDb, Color accent, double closeDb = double.NaN, double rangeDb = 28)
        {
            bool sameClose = double.IsNaN(closeDb) ? double.IsNaN(_close) : Math.Abs(closeDb - _close) < 0.05;
            if (Math.Abs(rmsDb - _rms) < 0.05 && Math.Abs(peakDb - _peak) < 0.05 && floorDb == _floor && accent == _accent &&
                sameClose && rangeDb == _range) return;
            _rms = rmsDb; _peak = peakDb; _floor = floorDb; _accent = accent; _close = closeDb; _range = rangeDb;
            InvalidateVisual();
        }

        private double X(double db) => ActualWidth * Math.Clamp((db - MinDb) / -MinDb, 0, 1);

        protected override Size MeasureOverride(Size available) => new(double.IsInfinity(available.Width) ? 200 : available.Width, 10);

        protected override void OnRender(DrawingContext dc)
        {
            double h = ActualHeight, w = ActualWidth;
            if (w < 2) return;
            dc.DrawRoundedRectangle(Track, null, new Rect(0, 0, w, h), h / 2, h / 2);
            if (double.IsFinite(_close))
            {
                // Far .. close: where sounds land on the radar
                double far = X(_close - _range), close = X(_close);
                if (close > far) dc.DrawRectangle(Band, null, new Rect(far, 0, close - far, h));
            }
            double rms = X(_rms);
            if (rms > 0.5)
            {
                var fill = new LinearGradientBrush(Color.FromArgb(0x90, _accent.R, _accent.G, _accent.B), _accent, 0);
                fill.Freeze();
                dc.DrawRoundedRectangle(fill, null, new Rect(0, 0, Math.Max(h, rms), h), h / 2, h / 2);
            }
            double peak = X(_peak);
            if (peak > 1) dc.DrawRectangle(PeakBrush, null, new Rect(Math.Min(w - 2, peak - 1), 0, 2, h));
            double floor = X(_floor);
            dc.DrawLine(FloorPen, new Point(floor, -3), new Point(floor, h + 3));
            if (double.IsFinite(_close))
            {
                double close = X(_close);
                dc.DrawLine(ClosePen, new Point(close, -3), new Point(close, h + 3));
            }
        }

        private static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private static Pen FrozenPen(Color c, double width)
        {
            var p = new Pen(Frozen(c), width);
            p.Freeze();
            return p;
        }
    }
}
