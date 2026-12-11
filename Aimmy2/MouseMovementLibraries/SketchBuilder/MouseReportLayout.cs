using System;
using System.Collections.Generic;
using System.Linq;

namespace Whales2.MouseMovementLibraries.SketchBuilder
{
    /// <summary>How the X / Y movement is stored in the mouse's HID report.</summary>
    internal enum XyFormat
    {
        /// <summary>One signed byte each: X at XOffset, Y at XOffset + 1.</summary>
        Bits8,
        /// <summary>Signed 16-bit little-endian each.</summary>
        Bits16,
        /// <summary>Two signed 12-bit values packed into 3 bytes (X low 8 bits, X high 4 / Y low 4, Y high 8).</summary>
        Packed12
    }

    /// <summary>The actions recorded on the sketch builder page, one at a time.</summary>
    internal enum CaptureStep
    {
        Neutral, LeftClick, RightClick, WheelUp, WheelDown, MoveRight, MoveLeft, MoveUp, MoveDown
    }

    /// <summary>Where each field is in the mouse's HID report, as the generated sketch reads it.</summary>
    internal sealed record MouseReportLayout(
        int ReportLength,
        int ReportId,          // -1 = the report has no ID byte
        int ButtonsOffset,
        byte LeftMask,
        byte RightMask,
        byte MiddleMask,
        int XOffset,
        int YOffset,
        XyFormat Format,
        int WheelOffset,       // -1 = no wheel found
        int Endpoint = -1)     // the mouse's endpoint on the USB Host Shield; -1 = any
    {
        /// <summary>Shortest report the sketch accepts: everything it reads must be inside it.</summary>
        public int MinLength
        {
            get
            {
                int end = Math.Max(ButtonsOffset, WheelOffset) + 1;
                int xyEnd = Format switch
                {
                    XyFormat.Bits8 => Math.Max(XOffset, YOffset) + 1,
                    XyFormat.Bits16 => YOffset + 2,
                    _ => XOffset + 3
                };
                return Math.Max(end, xyEnd);
            }
        }

        public string Describe()
        {
            string xy = Format switch
            {
                XyFormat.Bits8 => $"X byte {XOffset}, Y byte {YOffset} (8-bit)",
                XyFormat.Bits16 => $"X bytes {XOffset}-{XOffset + 1}, Y bytes {YOffset}-{YOffset + 1} (16-bit)",
                _ => $"X and Y packed in bytes {XOffset}-{XOffset + 2} (12-bit)"
            };
            string id = (Endpoint >= 0 ? $"endpoint {Endpoint}, " : "") + (ReportId >= 0 ? $"report ID {ReportId}, " : "");
            string wheel = WheelOffset >= 0 ? $"wheel byte {WheelOffset}" : "no wheel found";
            return $"{ReportLength}-byte reports, {id}buttons byte {ButtonsOffset} (left 0x{LeftMask:X2}, right 0x{RightMask:X2}), {xy}, {wheel}";
        }

        /// <summary>Decodes movement from one report with this layout (used to check the detection).</summary>
        public (int dx, int dy) ReadXy(byte[] r)
        {
            switch (Format)
            {
                case XyFormat.Bits8:
                    return ((sbyte)r[XOffset], (sbyte)r[YOffset]);
                case XyFormat.Bits16:
                    return ((short)(r[XOffset] | (r[XOffset + 1] << 8)), (short)(r[YOffset] | (r[YOffset + 1] << 8)));
                default:
                    int x = r[XOffset] | ((r[XOffset + 1] & 0x0F) << 8);
                    int y = (r[XOffset + 1] >> 4) | (r[XOffset + 2] << 4);
                    return (SignExtend12(x), SignExtend12(y));
            }
        }

        private static int SignExtend12(int v) => (v & 0x800) != 0 ? v - 0x1000 : v;
    }

    /// <summary>
    /// Works out a mouse's report layout from reports recorded while the user did one action at a time,
    /// by looking at which bytes change (and how) compared with the mouse at rest.
    /// </summary>
    internal static class MouseReportAnalyzer
    {
        public sealed record Result(MouseReportLayout? Layout, List<string> Problems, List<string> Notes);

        private static readonly CaptureStep[] MoveSteps = { CaptureStep.MoveRight, CaptureStep.MoveLeft, CaptureStep.MoveUp, CaptureStep.MoveDown };

        /// <summary>Reports from one endpoint (old report loggers don't say which: endpoint -1).</summary>
        public static Result Analyze(IReadOnlyDictionary<CaptureStep, List<byte[]>> captures) =>
            Analyze(captures.ToDictionary(c => c.Key, c => c.Value.Select(r => new HidReport(-1, r)).ToList()));

        public static Result Analyze(IReadOnlyDictionary<CaptureStep, List<HidReport>> captures)
        {
            var problems = new List<string>();
            var notes = new List<string>();
            List<HidReport> Raw(CaptureStep step) => captures.TryGetValue(step, out var list) ? list : new List<HidReport>();

            // The mouse's own reports: a mouse (or its receiver) can have several interfaces (keyboard, media keys, vendor
            // messages). The movement comes from the endpoint that sends the most while moving, in its most common report.
            var moving = MoveSteps.SelectMany(Raw).ToList();
            int endpoint = moving.Count == 0 ? -1 : moving.GroupBy(r => r.Endpoint).OrderByDescending(g => g.Count()).First().Key;
            var movingData = moving.Where(r => r.Endpoint == endpoint).Select(r => r.Data).ToList();
            int n = movingData.Count == 0 ? 0
                : movingData.GroupBy(r => r.Length).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).First().Key;

            // A report ID is a first byte that's the same (and not zero) in every movement report
            var movingReports = movingData.Where(r => r.Length == n).ToList();
            int reportId = n > 1 && movingReports.Count > 0 && movingReports[0][0] != 0 && movingReports.All(r => r[0] == movingReports[0][0])
                ? movingReports[0][0] : -1;
            bool Mine(HidReport r) => r.Endpoint == endpoint && r.Data.Length == n && (reportId < 0 || r.Data[0] == reportId);
            List<byte[]> Get(CaptureStep step) => Raw(step).Where(Mine).Select(r => r.Data).ToList();

            foreach (CaptureStep step in Enum.GetValues(typeof(CaptureStep)))
            {
                // "Mouse at rest" may send nothing at all: a still mouse doesn't report
                if (step != CaptureStep.Neutral && Get(step).Count == 0)
                    problems.Add($"Nothing recorded for \"{StepTitle(step)}\".");
            }
            if (problems.Count > 0 || n == 0)
                return new Result(null, problems, notes);

            // The mouse at rest, per byte: every step votes with its own most common value, and the value most steps vote
            // for wins (zero wins a tie). Not one single report (a mouse at 1000 Hz sends tiny one-count moves while a hand
            // rests on it), and not all reports together (one long slow move would outvote everything else).
            static byte Mode(IEnumerable<byte> values) =>
                values.GroupBy(v => v).OrderByDescending(g => g.Count()).ThenBy(g => g.Key == 0 ? 0 : 1).ThenBy(g => g.Key).First().Key;
            var steps = captures.Keys.Select(Get).Where(list => list.Count > 0).ToList();
            var neutral = new byte[n];
            for (int i = 0; i < n; i++)
                neutral[i] = Mode(steps.Select(list => Mode(list.Select(r => r[i]))));

            // Fraction of a step's reports where byte i differs from the mouse at rest
            double Changed(CaptureStep step, int i)
            {
                var reports = Get(step);
                return reports.Count == 0 ? 0 : reports.Count(r => r[i] != neutral[i]) / (double)reports.Count;
            }

            int first = reportId >= 0 ? 1 : 0;

            // Buttons: the byte that changes most when a button is held
            int buttons = Enumerable.Range(first, n - first)
                .OrderByDescending(i => Changed(CaptureStep.LeftClick, i) + Changed(CaptureStep.RightClick, i))
                .ThenBy(i => i).First();
            byte leftMask = MostCommonDiff(Get(CaptureStep.LeftClick), neutral, buttons);
            byte rightMask = MostCommonDiff(Get(CaptureStep.RightClick), neutral, buttons);
            if (leftMask == 0 || rightMask == 0 || leftMask == rightMask)
                problems.Add("Couldn't tell the left and right buttons apart. Record them again, holding the button down.");
            byte middleMask = (byte)(leftMask == 0x01 && rightMask == 0x02 ? 0x04 : 0);
            if (middleMask == 0) notes.Add("Middle button not mapped (unusual button bits).");

            double Lr(int i) => (Changed(CaptureStep.MoveRight, i) + Changed(CaptureStep.MoveLeft, i)) / 2;
            double Ud(int i) => (Changed(CaptureStep.MoveUp, i) + Changed(CaptureStep.MoveDown, i)) / 2;

            var candidates = Enumerable.Range(first, n - first).Where(i => i != buttons).ToList();
            int x = candidates.Where(i => Lr(i) >= 0.4 && Lr(i) > Ud(i)).DefaultIfEmpty(-1).First();
            if (x < 0)
            {
                problems.Add("Couldn't find the X movement. Record \"Move right\" and \"Move left\" again, moving steadily.");
                return new Result(null, problems, notes);
            }

            // 16-bit X: the byte after X's low byte is its high byte: FF in left moves and 00 in right moves (counted
            // where the low byte moved), and it reacts less to up/down than the byte after it. (8-bit has Y there, and
            // packed 12-bit has Y's low nibble on top, so both react more to up/down than the byte after.)
            static double Share(List<byte[]> reports, Func<byte[], bool> test) =>
                reports.Count == 0 ? 0 : reports.Count(test) / (double)reports.Count;
            bool x16 = x + 3 < n && Ud(x + 1) < Ud(x + 2) &&
                       Share(Get(CaptureStep.MoveLeft).Where(r => (sbyte)r[x] < 0).ToList(), r => r[x + 1] == 0xFF) >= 0.85 &&
                       Share(Get(CaptureStep.MoveRight).Where(r => (sbyte)r[x] > 0).ToList(), r => r[x + 1] == 0x00) >= 0.85;

            // Y: the first byte after X (after its high byte for 16-bit) that changes mostly when moving up/down
            int y = candidates.Where(i => i > (x16 ? x + 1 : x) && Ud(i) >= 0.4 && Ud(i) > Lr(i) * 0.8).DefaultIfEmpty(-1).First();
            if (y < 0)
            {
                problems.Add("Couldn't find the Y movement. Record \"Move up\" and \"Move down\" again, moving steadily.");
                return new Result(null, problems, notes);
            }

            XyFormat format;
            if (x16)
            {
                format = XyFormat.Bits16;
            }
            else if (y == x + 1)
            {
                // Either 8-bit X/Y, or 12-bit packed where byte x+1 holds X's high nibble (low) and Y's low nibble (high)
                bool lowNibbleOnLr = NibbleChanges(Get(CaptureStep.MoveLeft), neutral, x + 1, low: true);
                bool highNibbleOnUd = NibbleChanges(Get(CaptureStep.MoveUp).Concat(Get(CaptureStep.MoveDown)).ToList(), neutral, x + 1, low: false);
                bool byte2OnUd = x + 2 < n && Ud(x + 2) >= 0.3;
                format = lowNibbleOnLr && highNibbleOnUd && byte2OnUd ? XyFormat.Packed12 : XyFormat.Bits8;
            }
            else
            {
                // Y right after a byte that isn't X's sign: 16-bit (as before); further on, two separate 8-bit values
                format = y == x + 2 ? XyFormat.Bits16 : XyFormat.Bits8;
            }
            if (format == XyFormat.Bits16 && y + 1 >= n)
            {
                problems.Add("The X/Y values run past the end of the report.");
                return new Result(null, problems, notes);
            }

            var used = new HashSet<int> { buttons, x, y };
            if (format == XyFormat.Bits16) { used.Add(x + 1); used.Add(y + 1); }
            if (format == XyFormat.Packed12) used.Add(x + 2);

            double Wheel(int i) => (Changed(CaptureStep.WheelUp, i) + Changed(CaptureStep.WheelDown, i)) / 2;
            int wheel = candidates.Where(i => !used.Contains(i) && Wheel(i) >= 0.3)
                .OrderByDescending(Wheel).ThenBy(i => i).DefaultIfEmpty(-1).First();
            if (wheel < 0) notes.Add("No scroll wheel byte found; scrolling won't pass through.");

            var layout = new MouseReportLayout(n, reportId, buttons, leftMask, rightMask, middleMask, x, y, format, wheel, endpoint);

            // Packed 12-bit and 16-bit can look alike: read as the wrong one, up/down comes out 16 times too big or small.
            // When packed 12-bit gives very different sizes for the two axes and 16-bit doesn't, it's 16-bit.
            if (format == XyFormat.Packed12 && x + 3 < n && SizeRatio(layout) is double packed && (packed > 10 || packed < 0.1))
            {
                var as16 = layout with { Format = XyFormat.Bits16, YOffset = x + 2, WheelOffset = wheel == x + 3 ? -1 : wheel };
                if (SizeRatio(as16) is double wide && wide <= 10 && wide >= 0.1) layout = as16;
            }

            // Check the directions decode the right way round
            CheckSign(layout, Get(CaptureStep.MoveRight), r => r.dx, positive: true, "Move right", problems);
            CheckSign(layout, Get(CaptureStep.MoveLeft), r => r.dx, positive: false, "Move left", problems);
            CheckSign(layout, Get(CaptureStep.MoveDown), r => r.dy, positive: true, "Move down", problems);
            CheckSign(layout, Get(CaptureStep.MoveUp), r => r.dy, positive: false, "Move up", problems);
            if (layout.WheelOffset >= 0)
            {
                CheckWheel(Get(CaptureStep.WheelUp), layout.WheelOffset, positive: true, "Wheel up", problems);
                CheckWheel(Get(CaptureStep.WheelDown), layout.WheelOffset, positive: false, "Wheel down", problems);
            }

            // A big difference is only worth a note: people often move slowly one way and flick the other
            if (SizeRatio(layout) is double ratio && (ratio > 20 || ratio < 0.05))
                notes.Add($"Up/down moves came out {(ratio > 1 ? ratio : 1 / ratio):0}x {(ratio > 1 ? "bigger" : "smaller")} than left/right. " +
                          "If the cursor moves oddly through the board, record the four moves again at a similar speed.");

            return new Result(layout, problems, notes);

            // Typical up/down size over typical left/right size, as this layout decodes them (null without movement)
            double? SizeRatio(MouseReportLayout l)
            {
                var sideways = Get(CaptureStep.MoveLeft).Concat(Get(CaptureStep.MoveRight)).Select(r => Math.Abs(l.ReadXy(r).dx)).Where(v => v > 0).ToList();
                var upDown = Get(CaptureStep.MoveUp).Concat(Get(CaptureStep.MoveDown)).Select(r => Math.Abs(l.ReadXy(r).dy)).Where(v => v > 0).ToList();
                return sideways.Count > 0 && upDown.Count > 0 ? Median(upDown) / Median(sideways) : null;
            }
        }

        private static double Median(List<int> values)
        {
            var sorted = values.OrderBy(v => v).ToList();
            return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2.0;
        }

        public static string StepTitle(CaptureStep step) => step switch
        {
            CaptureStep.Neutral => "Mouse at rest",
            CaptureStep.LeftClick => "Left button",
            CaptureStep.RightClick => "Right button",
            CaptureStep.WheelUp => "Scroll up",
            CaptureStep.WheelDown => "Scroll down",
            CaptureStep.MoveRight => "Move right",
            CaptureStep.MoveLeft => "Move left",
            CaptureStep.MoveUp => "Move up",
            CaptureStep.MoveDown => "Move down",
            _ => step.ToString()
        };

        private static byte MostCommonDiff(List<byte[]> reports, byte[] neutral, int index) =>
            reports.Select(r => (byte)(r[index] ^ neutral[index])).Where(d => d != 0)
                .GroupBy(d => d).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();

        private static bool NibbleChanges(List<byte[]> reports, byte[] neutral, int index, bool low)
        {
            int mask = low ? 0x0F : 0xF0;
            return reports.Count > 0 && reports.Count(r => ((r[index] ^ neutral[index]) & mask) != 0) >= reports.Count * 0.3;
        }

        private static void CheckSign(MouseReportLayout layout, List<byte[]> reports, Func<(int dx, int dy), int> axis,
            bool positive, string name, List<string> problems)
        {
            var values = reports.Select(r => axis(layout.ReadXy(r))).Where(v => v != 0).ToList();
            if (values.Count == 0) { problems.Add($"\"{name}\" didn't record any movement on that axis."); return; }
            int right = values.Count(v => positive ? v > 0 : v < 0);
            if (right < values.Count * 0.7)
                problems.Add($"\"{name}\" decodes the wrong way round in {values.Count - right} of {values.Count} reports. Record it again, moving only in that direction.");
        }

        private static void CheckWheel(List<byte[]> reports, int index, bool positive, string name, List<string> problems)
        {
            var values = reports.Select(r => (int)(sbyte)r[index]).Where(v => v != 0).ToList();
            if (values.Count == 0) return;
            if (values.Count(v => positive ? v > 0 : v < 0) < values.Count * 0.7)
                problems.Add($"\"{name}\" decodes the wrong way round. Record it again.");
        }
    }
}
