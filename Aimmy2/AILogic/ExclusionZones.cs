using System.Drawing;
using System.Globalization;

namespace Whales2.AILogic
{
    /// <summary>A rectangle as X, Y, width and height. Zones are stored normalised (0..1 of the selected display).</summary>
    internal readonly record struct ZoneRect(double X, double Y, double W, double H)
    {
        public double Right => X + W;
        public double Bottom => Y + H;
    }

    /// <summary>
    /// Exclusion zones: parts of the screen (HUD, minimap, kill feed, your own weapon) where detections are ignored.
    /// Zones are normalised to the selected display so they survive resolution changes, and are converted to capture
    /// pixels every frame because the capture square can follow the mouse. A detection is excluded when the centre
    /// of its box lies inside a zone. The UI thread replaces <see cref="Current"/>; the AI thread only reads it.
    /// </summary>
    internal static class ExclusionZones
    {
        public const int MaxZones = 32;
        /// <summary>Smallest zone side kept when reading saved zones (normalised).</summary>
        public const double MinSize = 0.002;

        private static volatile ZoneRect[] _current = Array.Empty<ZoneRect>();

        /// <summary>The zones in use. The array is never changed after it is published.</summary>
        public static ZoneRect[] Current => _current;

        /// <summary>True while the zone editor is open: aiming and hotkeys pause (its mouse buttons and keys are the default aim keys).</summary>
        public static volatile bool EditorOpen;

        public static void Set(IEnumerable<ZoneRect> zones) => _current = Sanitize(zones);

        /// <summary>Clamps every zone inside 0..1, drops empty or broken ones and keeps at most <see cref="MaxZones"/>.</summary>
        public static ZoneRect[] Sanitize(IEnumerable<ZoneRect> zones)
        {
            var result = new List<ZoneRect>();
            foreach (var zone in zones)
            {
                if (result.Count >= MaxZones) break;
                if (!double.IsFinite(zone.X) || !double.IsFinite(zone.Y) || !double.IsFinite(zone.W) || !double.IsFinite(zone.H))
                    continue;

                double left = Math.Clamp(Math.Min(zone.X, zone.X + zone.W), 0, 1);
                double top = Math.Clamp(Math.Min(zone.Y, zone.Y + zone.H), 0, 1);
                double right = Math.Clamp(Math.Max(zone.X, zone.X + zone.W), 0, 1);
                double bottom = Math.Clamp(Math.Max(zone.Y, zone.Y + zone.H), 0, 1);
                // A zone that needed no change keeps its exact size (right - left would round it)
                double width = left == zone.X && right == zone.Right ? zone.W : right - left;
                double height = top == zone.Y && bottom == zone.Bottom ? zone.H : bottom - top;
                if (width < MinSize || height < MinSize) continue;

                result.Add(new ZoneRect(left, top, width, height));
            }
            return result.ToArray();
        }

        /// <summary>"x,y,w,h;x,y,w,h" with invariant numbers, normalised to the display.</summary>
        public static string Format(IEnumerable<ZoneRect> zones) =>
            string.Join(";", Sanitize(zones).Select(z => string.Join(",", F(z.X), F(z.Y), F(z.W), F(z.H))));

        /// <summary>Reads <see cref="Format"/>'s text. Unreadable entries are skipped, the rest are kept.</summary>
        public static ZoneRect[] Parse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return Array.Empty<ZoneRect>();

            var zones = new List<ZoneRect>();
            foreach (var entry in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = entry.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length != 4) continue;

                var values = new double[4];
                bool ok = true;
                for (int i = 0; i < 4 && ok; i++)
                    ok = double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]);
                if (ok) zones.Add(new ZoneRect(values[0], values[1], values[2], values[3]));
            }
            return Sanitize(zones);
        }

        /// <summary>
        /// Converts normalised zones to this frame's capture pixels. The display and the capture square are in the
        /// same absolute screen pixels (the capture is 1:1). Zones that miss the capture square are left out.
        /// Returns how many were written to <paramref name="destination"/>.
        /// </summary>
        public static int ToCapture(ZoneRect[] zones, double displayLeft, double displayTop, double displayWidth, double displayHeight,
            double captureLeft, double captureTop, double captureSize, RectangleF[] destination)
        {
            if (displayWidth <= 0 || displayHeight <= 0 || captureSize <= 0) return 0;

            int count = 0;
            foreach (var zone in zones)
            {
                if (count >= destination.Length) break;

                double left = displayLeft + zone.X * displayWidth - captureLeft;
                double top = displayTop + zone.Y * displayHeight - captureTop;
                double width = zone.W * displayWidth;
                double height = zone.H * displayHeight;
                if (left >= captureSize || top >= captureSize || left + width <= 0 || top + height <= 0) continue;

                destination[count++] = new RectangleF((float)left, (float)top, (float)width, (float)height);
            }
            return count;
        }

        /// <summary>True when the point (a box centre, in capture pixels) lies in one of the first <paramref name="count"/> zones.
        /// Left and top edges are inside, right and bottom edges are not, so neighbouring zones never both claim a point.</summary>
        public static bool ContainsPoint(RectangleF[] zones, int count, float x, float y)
        {
            for (int i = 0; i < count; i++)
            {
                var zone = zones[i];
                if (x >= zone.X && x < zone.X + zone.Width && y >= zone.Y && y < zone.Y + zone.Height)
                    return true;
            }
            return false;
        }

        // "value == 0 ? 0" turns -0 into 0, which would otherwise be written as "-0"
        private static string F(double value) => (value == 0 ? 0 : value).ToString("0.####", CultureInfo.InvariantCulture);
    }

    /// <summary>Which part of a zone the pointer grabbed in the zone editor.</summary>
    internal enum ZoneHandle { None, Move, Left, Top, Right, Bottom, TopLeft, TopRight, BottomLeft, BottomRight }

    /// <summary>
    /// Editor geometry, in the editor's own units (DIPs on the editor window): hit testing, drawing, moving and
    /// resizing zones, always kept inside the bounds.
    /// </summary>
    internal static class ZoneEditing
    {
        /// <summary>
        /// What a press at (x, y) grabs: a corner, then an edge (within <paramref name="grip"/>), then the inside.
        /// Inside a small zone the edges reach in at most a third of its size, so its middle still moves it.
        /// </summary>
        public static ZoneHandle HitTest(ZoneRect zone, double x, double y, double grip)
        {
            if (x < zone.X - grip || x > zone.Right + grip || y < zone.Y - grip || y > zone.Bottom + grip)
                return ZoneHandle.None;

            double reachX = Math.Min(grip, zone.W / 3), reachY = Math.Min(grip, zone.H / 3);
            bool left = x <= zone.X + reachX;
            bool right = !left && x >= zone.Right - reachX;
            bool top = y <= zone.Y + reachY;
            bool bottom = !top && y >= zone.Bottom - reachY;

            if (top && left) return ZoneHandle.TopLeft;
            if (top && right) return ZoneHandle.TopRight;
            if (bottom && left) return ZoneHandle.BottomLeft;
            if (bottom && right) return ZoneHandle.BottomRight;
            if (left) return ZoneHandle.Left;
            if (right) return ZoneHandle.Right;
            if (top) return ZoneHandle.Top;
            if (bottom) return ZoneHandle.Bottom;

            bool inside = x >= zone.X && x <= zone.Right && y >= zone.Y && y <= zone.Bottom;
            return inside ? ZoneHandle.Move : ZoneHandle.None;
        }

        /// <summary>The zone dragged out between two points, clipped to the bounds.</summary>
        public static ZoneRect FromCorners(double x0, double y0, double x1, double y1, double boundsWidth, double boundsHeight)
        {
            double left = Math.Clamp(Math.Min(x0, x1), 0, boundsWidth);
            double right = Math.Clamp(Math.Max(x0, x1), 0, boundsWidth);
            double top = Math.Clamp(Math.Min(y0, y1), 0, boundsHeight);
            double bottom = Math.Clamp(Math.Max(y0, y1), 0, boundsHeight);
            return new ZoneRect(left, top, right - left, bottom - top);
        }

        /// <summary>The zone shifted by (dx, dy), stopped at the bounds without changing its size.</summary>
        public static ZoneRect Move(ZoneRect zone, double dx, double dy, double boundsWidth, double boundsHeight)
        {
            double x = Math.Clamp(zone.X + dx, 0, Math.Max(0, boundsWidth - zone.W));
            double y = Math.Clamp(zone.Y + dy, 0, Math.Max(0, boundsHeight - zone.H));
            return zone with { X = x, Y = y };
        }

        /// <summary>
        /// The zone with the grabbed edges or corner moved by (dx, dy). An edge stops at the bounds and at
        /// <paramref name="minSize"/> from the opposite edge, so the zone never flips or vanishes.
        /// </summary>
        public static ZoneRect Resize(ZoneRect zone, ZoneHandle handle, double dx, double dy, double minSize,
            double boundsWidth, double boundsHeight)
        {
            double left = zone.X, top = zone.Y, right = zone.Right, bottom = zone.Bottom;

            if (handle is ZoneHandle.Left or ZoneHandle.TopLeft or ZoneHandle.BottomLeft)
                left = Math.Clamp(left + dx, 0, Math.Max(0, right - minSize));
            if (handle is ZoneHandle.Right or ZoneHandle.TopRight or ZoneHandle.BottomRight)
                right = Math.Clamp(right + dx, Math.Min(boundsWidth, left + minSize), boundsWidth);
            if (handle is ZoneHandle.Top or ZoneHandle.TopLeft or ZoneHandle.TopRight)
                top = Math.Clamp(top + dy, 0, Math.Max(0, bottom - minSize));
            if (handle is ZoneHandle.Bottom or ZoneHandle.BottomLeft or ZoneHandle.BottomRight)
                bottom = Math.Clamp(bottom + dy, Math.Min(boundsHeight, top + minSize), boundsHeight);

            return new ZoneRect(left, top, right - left, bottom - top);
        }

        public static ZoneRect Normalize(ZoneRect zone, double boundsWidth, double boundsHeight) =>
            new(zone.X / boundsWidth, zone.Y / boundsHeight, zone.W / boundsWidth, zone.H / boundsHeight);

        public static ZoneRect Denormalize(ZoneRect zone, double boundsWidth, double boundsHeight) =>
            new(zone.X * boundsWidth, zone.Y * boundsHeight, zone.W * boundsWidth, zone.H * boundsHeight);
    }
}
