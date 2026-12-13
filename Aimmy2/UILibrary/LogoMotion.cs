namespace Whales2.UILibrary
{
    /// <summary>
    /// Motion of the Whales logo, in logo units (the 24x24 grid of Logo.Lines / Logo.Tail, centre 12,12).
    /// Shared by the start-up splash and the sidebar's animated whale so the tail moves the same way in both.
    /// </summary>
    internal static class LogoMotion
    {
        public const double RingRadius = 8.2, LineWidth = 1.8;

        /// <summary>The four ticks of Logo.Lines (top, right, bottom, left): ends and the outward direction.</summary>
        public static readonly (double X1, double Y1, double X2, double Y2, double OutX, double OutY)[] Ticks =
        {
            (12, 1.8, 12, 5, 0, -1),
            (19, 12, 22.2, 12, 1, 0),
            (12, 19, 12, 22.2, 0, 1),
            (1.8, 12, 5, 12, -1, 0),
        };

        /// <summary>Offset, turn (degrees, about 12,12) and scale (about 12,12) of the tail.</summary>
        public readonly record struct TailPose(double X, double Y, double Angle, double ScaleX, double ScaleY)
        {
            public static readonly TailPose Rest = new(0, 0, 0, 1, 1);
        }

        /// <summary>
        /// The tail on its way down at swoop progress <paramref name="u"/> (0..1): a curve from the top right,
        /// turning upright and speeding up into the water. Ends at rest.
        /// </summary>
        public static TailPose Swoop(double u)
        {
            double e = Math.Pow(u, 2.1);   // accelerates into the water
            double a = (1 - e) * (1 - e), b = 2 * (1 - e) * e;
            // Quadratic curve from (11,-21) with control point (-9,-13); its end point is (0,0)
            double x = a * 11 + b * -9;
            double y = a * -21 + b * -13;
            double scale = 0.82 + 0.18 * e;
            return new TailPose(x, y, 30 * (1 - e), scale, scale);
        }

        /// <summary>How visible the swooping tail is: it fades in over the first part of the swoop.</summary>
        public static double SwoopFade(double u) => Math.Clamp(u / 0.15, 0, 1);

        /// <summary>The tail <paramref name="since"/> seconds after landing: it squashes and springs back.</summary>
        public static TailPose Landing(double since)
        {
            double wobble = Math.Exp(-8 * since) * Math.Cos(16 * since);
            return new TailPose(0, 0.6 * Math.Exp(-6 * since) * Math.Sin(12 * since), 0, 1 + 0.14 * wobble, 1 - 0.2 * wobble);
        }

        /// <summary>Scale of the ring and ticks <paramref name="since"/> seconds after the tail lands.</summary>
        public static double LandingPulse(double since) => 1 + 0.1 * Math.Exp(-7 * since) * Math.Sin(13 * since);

        public static double Progress(double t, double start, double duration) => Math.Clamp((t - start) / duration, 0, 1);
        public static double EaseOut(double p) => 1 - Math.Pow(1 - p, 3);
        public static double EaseOutBack(double p)
        {
            const double c1 = 1.70158, c3 = c1 + 1;
            return p <= 0 ? 0 : 1 + c3 * Math.Pow(p - 1, 3) + c1 * Math.Pow(p - 1, 2);
        }
    }
}
