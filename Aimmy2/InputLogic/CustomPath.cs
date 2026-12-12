using System.Globalization;

namespace InputLogic
{
    /// <summary>
    /// The "Custom" movement path: a cubic-bezier easing for how fast the crosshair moves along the route
    /// (like CSS cubic-bezier: x is time, y is progress towards the target) plus a sideways bow. The bow is a
    /// shape, not a timing: sideways offset = bow * 4 * along * (1 - along), so the route is the same arc
    /// whatever the easing, and it is 0 at the start and on the target.
    /// Immutable; the UI thread swaps <see cref="Current"/> and the aim thread only reads it.
    /// </summary>
    internal sealed class CustomPath
    {
        /// <summary>Progress may dip below the start or overshoot the target this far (beyond it the route
        /// grows past AimPathController's divergence limit and would be abandoned).</summary>
        public const double MinY = -0.5, MaxY = 1.5;
        /// <summary>Largest sideways bow, as a share of the distance (the built-in paths stay within this too).</summary>
        public const double MaxBow = 0.45;

        public static readonly CustomPath Default = new(0.25, 0.1, 0.25, 1.0, 0.12, false);

        private static volatile CustomPath _current = Default;

        /// <summary>The curve the aim follows when "Custom" is picked.</summary>
        public static CustomPath Current
        {
            get => _current;
            set => _current = value ?? Default;
        }

        public double X1 { get; }
        public double Y1 { get; }
        public double X2 { get; }
        public double Y2 { get; }
        /// <summary>Sideways bow at the middle of the route, as a share of the distance. Negative bows the other way.</summary>
        public double Bow { get; }
        /// <summary>Bow to a random side on each new route instead of always the same side.</summary>
        public bool Mirror { get; }

        /// <summary>Values are clamped to their ranges and kept to 3 decimals, so <see cref="Format"/> and
        /// <see cref="Parse"/> give back exactly the same curve.</summary>
        public CustomPath(double x1, double y1, double x2, double y2, double bow, bool mirror)
        {
            X1 = Clamp(x1, 0, 1, 0.25);
            Y1 = Clamp(y1, MinY, MaxY, 0.1);
            X2 = Clamp(x2, 0, 1, 0.25);
            Y2 = Clamp(y2, MinY, MaxY, 1.0);
            Bow = Clamp(bow, -MaxBow, MaxBow, 0);
            Mirror = mirror;
        }

        public CustomPath WithHandles(double x1, double y1, double x2, double y2) => new(x1, y1, x2, y2, Bow, Mirror);
        public CustomPath WithBow(double bow) => new(X1, Y1, X2, Y2, bow, Mirror);
        public CustomPath WithMirror(bool mirror) => new(X1, Y1, X2, Y2, Bow, mirror);

        /// <summary>Route at progress p (0..1): along = towards the target (1 = on it), lateral = sideways share.</summary>
        public (double Along, double Lateral) Evaluate(double p, int side)
        {
            if (!(p > 0)) return (0, 0);
            if (p >= 1) return (1, 0);

            double along = Ease(p);
            return (along, side * Bow * 4 * along * (1 - along));
        }

        /// <summary>Progress towards the target at time p: y of the bezier where its x equals p.</summary>
        public double Ease(double p)
        {
            if (!(p > 0)) return 0;
            if (p >= 1) return 1;
            return Bezier(SolveT(p), Y1, Y2);
        }

        /// <summary>The easing curve at bezier parameter t (for drawing): x = time, y = progress.</summary>
        public (double X, double Y) CurvePoint(double t)
        {
            t = Math.Clamp(t, 0, 1);
            return (Bezier(t, X1, X2), Bezier(t, Y1, Y2));
        }

        // x(t) is monotonic for x1, x2 in 0..1, so Newton steps with a bisection fallback always converge
        private double SolveT(double x)
        {
            double t = x;
            for (int i = 0; i < 8; i++)
            {
                double error = Bezier(t, X1, X2) - x;
                if (Math.Abs(error) < 1e-10) return t;
                double slope = BezierSlope(t, X1, X2);
                if (Math.Abs(slope) < 1e-6) break;
                t -= error / slope;
                if (t < 0 || t > 1) break;
            }

            // Where the curve's x is (nearly) flat Newton stalls; halving the interval always gets there
            double lo = 0, hi = 1;
            while (hi - lo > 1e-10)
            {
                t = (lo + hi) / 2;
                if (Bezier(t, X1, X2) < x) lo = t; else hi = t;
            }
            return (lo + hi) / 2;
        }

        // Cubic bezier from 0 to 1 with the two inner control values a and b
        private static double Bezier(double t, double a, double b)
        {
            double u = 1 - t;
            return 3 * u * u * t * a + 3 * u * t * t * b + t * t * t;
        }

        private static double BezierSlope(double t, double a, double b)
        {
            double u = 1 - t;
            return 3 * u * u * a + 6 * u * t * (b - a) + 3 * t * t * (1 - b);
        }

        /// <summary>"x1,y1,x2,y2,bow,mirror" with invariant numbers (mirror is 0 or 1).</summary>
        public string Format() => string.Join(",",
            F(X1), F(Y1), F(X2), F(Y2), F(Bow), Mirror ? "1" : "0");

        /// <summary>Reads <see cref="Format"/>'s text; anything unreadable gives <see cref="Default"/>.</summary>
        public static CustomPath Parse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return Default;

            var parts = text.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 4) return Default;

            var values = new double[6];
            for (int i = 0; i < Math.Min(parts.Length, 6); i++)
            {
                if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) || !double.IsFinite(values[i]))
                    return Default;
            }

            bool mirror = parts.Length >= 6 && values[5] != 0;
            double bow = parts.Length >= 5 ? values[4] : 0;
            return new CustomPath(values[0], values[1], values[2], values[3], bow, mirror);
        }

        public bool SameAs(CustomPath other) =>
            X1 == other.X1 && Y1 == other.Y1 && X2 == other.X2 && Y2 == other.Y2 && Bow == other.Bow && Mirror == other.Mirror;

        // "value == 0 ? 0" turns -0 into 0, which would otherwise be written as "-0"
        private static string F(double value) => (value == 0 ? 0 : value).ToString("0.###", CultureInfo.InvariantCulture);

        private static double Clamp(double value, double min, double max, double fallback) =>
            double.IsFinite(value) ? Math.Round(Math.Clamp(value, min, max), 3) : fallback;
    }
}
