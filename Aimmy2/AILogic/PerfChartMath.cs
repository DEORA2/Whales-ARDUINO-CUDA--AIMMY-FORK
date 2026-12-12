using System.Globalization;

namespace Whales2.AILogic
{
    /// <summary>A y-axis from 0 to <paramref name="Top"/> with a gridline every <paramref name="Step"/>.</summary>
    internal readonly record struct ChartAxis(double Top, double Step);

    /// <summary>The Performance graphs' math, kept free of WPF types so it can be checked without rendering.</summary>
    internal static class PerfChartMath
    {
        /// <summary>The highest point stays a tenth of the height under the top gridline (fits the write head's halo).</summary>
        public const double AxisHeadroom = 1.1;

        /// <summary>Shrink only once the line sits clearly under the lower top, so the axis can't flip at a boundary.</summary>
        public const double AxisShrinkMargin = 1.15;

        /// <summary>Same cap as WhaleStatusLogo: every redraw of the layered main window costs CPU.</summary>
        public const double MaxStepsPerSecond = 30;

        /// <summary>WCAG 2.1 non-text contrast minimum for graphical objects.</summary>
        public const double MinLineContrast = 3.0;

        private static readonly double[] StepMultiples = { 1, 2, 2.5, 5, 10 };

        /// <summary>3 or 4 round steps from 0, with the peak between 61 % and 91 % of the height.</summary>
        public static ChartAxis AxisFor(double peak)
        {
            if (!double.IsFinite(peak) || peak <= 0) return new ChartAxis(1, 0.5);
            double r = peak * AxisHeadroom;
            double power = Math.Pow(10, Math.Floor(Math.Log10(r / 4)));
            double step = 10 * power;
            foreach (double multiple in StepMultiples)
            {
                if (4 * multiple * power >= r)
                {
                    step = multiple * power;
                    break;
                }
            }
            double steps = Math.Ceiling(r / step - 1e-9);
            // Round away binary noise from powers of ten below 1 (0.1 * 3 = 0.30000000000000004)
            return new ChartAxis(Math.Round(steps * step, 10), Math.Round(step, 10));
        }

        /// <summary>Grows at once, shrinks only when the peak is clearly under the lower top.</summary>
        public static ChartAxis NextAxis(ChartAxis current, double peak)
        {
            if (!double.IsFinite(peak) || peak <= 0) return current;
            if (peak * AxisHeadroom > current.Top) return AxisFor(peak);
            if (AxisFor(peak * AxisShrinkMargin).Top < current.Top) return AxisFor(peak);
            return current;
        }

        /// <summary>The highest value (and band top) of the points from <paramref name="from"/> to <paramref name="to"/>; 0 if none.</summary>
        public static double VisiblePeak(PerfSeriesData series, long from, long to)
        {
            double peak = 0;
            foreach (var run in series.Runs)
            {
                if (run.Length == 0 || run[^1].Time < from || run[0].Time > to) continue;
                foreach (var p in run)
                {
                    if (p.Time < from || p.Time > to) continue;
                    double v = series.HasBand ? Math.Max(p.Value, p.High) : p.Value;
                    if (v > peak) peak = v;
                }
            }
            return peak;
        }

        /// <summary>
        /// Steffen (1990) monotone tangents, as d3's curveMonotoneX: the curve never overshoots its knots. Homogeneous in both
        /// axes, so DIP or value space give the same curve.
        /// </summary>
        public static void MonotoneTangents(ReadOnlySpan<double> x, ReadOnlySpan<double> y, Span<double> m)
        {
            int n = x.Length;
            if (n == 0) return;
            if (n == 1)
            {
                m[0] = 0;
                return;
            }
            if (n == 2)
            {
                m[0] = m[1] = (y[1] - y[0]) / (x[1] - x[0]);
                return;
            }
            for (int i = 1; i < n - 1; i++)
            {
                double h0 = x[i] - x[i - 1], h1 = x[i + 1] - x[i];
                double s0 = (y[i] - y[i - 1]) / h0, s1 = (y[i + 1] - y[i]) / h1;
                double p = (s0 * h1 + s1 * h0) / (h0 + h1);
                m[i] = (Math.Sign(s0) + Math.Sign(s1)) * Math.Min(Math.Min(Math.Abs(s0), Math.Abs(s1)), 0.5 * Math.Abs(p));
            }
            m[0] = (3 * (y[1] - y[0]) / (x[1] - x[0]) - m[1]) / 2;
            m[n - 1] = (3 * (y[n - 1] - y[n - 2]) / (x[n - 1] - x[n - 2]) - m[n - 2]) / 2;
        }

        /// <summary>
        /// The curve's y at <paramref name="atX"/> (NaN outside the knots). Bézier control points sit at x-thirds, so x is
        /// linear in t and the segment is a cubic Hermite in t: no root solving.
        /// </summary>
        public static double ValueAt(ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> m, double atX)
        {
            int n = x.Length;
            if (n == 0 || double.IsNaN(atX) || atX < x[0] || atX > x[n - 1]) return double.NaN;
            if (n == 1) return y[0];
            int lo = 0, hi = n - 1;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) >> 1;
                if (x[mid] <= atX) lo = mid; else hi = mid;
            }
            double h = x[hi] - x[lo];
            if (h <= 0) return y[lo];
            double t = (atX - x[lo]) / h, t2 = t * t, t3 = t2 * t;
            return (2 * t3 - 3 * t2 + 1) * y[lo] + (t3 - 2 * t2 + t) * h * m[lo] + (-2 * t3 + 3 * t2) * y[hi] + (t3 - t2) * h * m[hi];
        }

        /// <summary>The time for one device pixel of motion, between the frame cap and the page tick.</summary>
        public static TimeSpan StepInterval(double plotWidthDip, double rangeSeconds, double dpiScale)
        {
            double pixels = plotWidthDip * dpiScale;
            double seconds = pixels > 0 && rangeSeconds > 0 ? rangeSeconds / pixels : PerfSeries.RebuildTickSeconds;
            return TimeSpan.FromSeconds(Math.Clamp(seconds, 1 / MaxStepsPerSecond, PerfSeries.RebuildTickSeconds));
        }

        public static double SnapToDevice(double dip, double dpiScale) => Math.Round(dip * dpiScale) / dpiScale;

        /// <summary>Same rule as WhaleStatusLogo and Live View: only move while Whales is focused and Windows animations are on.</summary>
        public static bool ScrollAllowed(bool pageShown, bool visible, bool minimised, bool active, bool clientAreaAnimation) =>
            pageShown && visible && !minimised && active && clientAreaAnimation;

        /// <summary>WCAG 2.1 contrast ratio (1 to 21).</summary>
        public static double ContrastRatio((byte R, byte G, byte B) a, (byte R, byte G, byte B) b)
        {
            double la = Luminance(a), lb = Luminance(b);
            return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        }

        /// <summary>The accent, lifted toward white in 10 % steps until the line stands out enough from the panel.</summary>
        public static (byte R, byte G, byte B) ContrastSafe((byte R, byte G, byte B) accent, (byte R, byte G, byte B) background)
        {
            var color = accent;
            for (int i = 1; i <= 10 && ContrastRatio(color, background) < MinLineContrast; i++)
            {
                double f = i / 10.0;
                color = (Lift(accent.R, f), Lift(accent.G, f), Lift(accent.B, f));
            }
            return color;
        }

        /// <summary>"34 s ago" under a minute, "4 min 5 s ago" from a minute up.</summary>
        public static string FormatAgo(double seconds)
        {
            int total = (int)Math.Round(Math.Max(0, seconds));
            return total < 60 ? $"{total} s ago" : $"{total / 60} min {total % 60} s ago";
        }

        public static string AxisLabel(double value) => value.ToString("0.##", CultureInfo.CurrentCulture);

        public static double EaseOutCubic(double u)
        {
            u = Math.Clamp(u, 0, 1);
            double v = 1 - u;
            return 1 - v * v * v;
        }

        private static byte Lift(byte channel, double fraction) => (byte)Math.Round(channel + (255 - channel) * fraction);

        private static double Luminance((byte R, byte G, byte B) c) =>
            0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);

        private static double Linear(byte channel)
        {
            double c = channel / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
    }
}
