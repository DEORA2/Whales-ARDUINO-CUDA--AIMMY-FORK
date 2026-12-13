using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Whales2.AILogic
{
    /// <summary>The middle of a time bucket (Stopwatch ticks) and what the line shows there. FPS: Low = High = Value.</summary>
    internal readonly record struct PerfPoint(long Time, double Value, double Low, double High);

    /// <summary>Drawable runs, oldest first. A run never crosses a pause, a thin bucket or a marker.</summary>
    internal sealed record PerfSeriesData(List<PerfPoint[]> Runs, bool HasBand);

    internal sealed record PerfStatsLine(double Min, double Average, double P95, int Count);

    /// <summary>What the Performance page draws for one time range.</summary>
    internal sealed record PerfChartData(
        long Origin,          // end of the newest final bucket (ticks)
        long BucketTicks,
        long FinalUntil,      // newest point Time whose curve segment to the point before won't change on a later build
        PerfSeriesData Fps,
        PerfSeriesData InferenceMs,
        PerfStatsLine? FpsStats,
        PerfStatsLine? InferenceStats,
        int Frames);

    /// <summary>
    /// Turns frame samples (oldest first) into graph runs and figures. Preview-only frames are left out. Buckets are fixed
    /// per range and aligned to absolute time, so a bucket comes out the same on every rebuild; only buckets that can't
    /// change any more are returned. A bucket must be at least half covered by aiming, so short taps and pauses leave a
    /// gap instead of a spike or a drop to 0.
    /// </summary>
    internal static class PerfSeries
    {
        /// <summary>Same as the FPS chip: frames further apart than this belong to different runs.</summary>
        public const double GapSeconds = 0.5;

        /// <summary>Points about 7 DIP apart on an ~836 DIP plot, so the curve reads as continuous.</summary>
        public const int PointsPerRange = 120;

        /// <summary>The first frames after a pause can be backlog frames that arrive fast. Not calibrated: check with a replay of a real export.</summary>
        public const int RunLeadInIntervals = 2;

        /// <summary>Same rule as the per-second FPS figures: at least half the bucket spent aiming. Doesn't depend on the frame rate.</summary>
        public const double MinBucketCoverage = 0.5;

        /// <summary>Averages away frame-pacing jitter without moving rises or dips in time.</summary>
        public const double SmoothSigmaBuckets = 1.5;

        /// <summary>Kernel cut at ±2 buckets: nearly all of the noise reduction of ±3, and one bucket less reveal lag.</summary>
        public const int SmoothRadius = 2;

        /// <summary>Points kept left of the range start, so the segment crossing the left edge has interior tangents.</summary>
        public const int LeftPoints = 2;

        /// <summary>The middle half of frames. Nearest-rank p10/p90 turn into min/max below 10 frames and bring single-frame spikes back.</summary>
        public const double BandLow = 0.25, BandHigh = 0.75;

        /// <summary>An old-style bucket count passed as the bucket length would build microsecond buckets: refuse instead.</summary>
        public const int MaxBuckets = 4096;

        /// <summary>The Performance page's timer.</summary>
        public const double RebuildTickSeconds = 0.5;

        /// <summary>Covers build time and dispatcher lateness inside the reveal lag.</summary>
        public const double BuildSlackSeconds = 0.25;

        private static readonly double[] Kernel = Enumerable.Range(0, SmoothRadius + 1)
            .Select(d => Math.Exp(-d * d / (2 * SmoothSigmaBuckets * SmoothSigmaBuckets))).ToArray();

        public static long BucketTicks(double rangeSeconds, double ticksPerSecond) =>
            Math.Max(1, (long)Math.Round(rangeSeconds / PointsPerRange * ticksPerSecond));

        /// <summary>
        /// Where the copy of the history must start for a range from <paramref name="start"/>: the smoothing margin, plus
        /// room for a run's lead-in that starts at the copy start to end before the first aggregated bucket.
        /// </summary>
        public static long CopyFrom(long start, long bucketTicks, double ticksPerSecond)
        {
            long gap = (long)(GapSeconds * ticksPerSecond);
            long first = FloorDiv(start, bucketTicks) - LeftPoints - SmoothRadius;
            return first * bucketTicks - (RunLeadInIntervals + 1) * gap - 1;
        }

        /// <summary>How far behind now the chart draws, so it only ever shows buckets that won't change.</summary>
        public static long RevealLagTicks(long bucketTicks, double ticksPerSecond) =>
            (long)((SmoothRadius + 2.5) * bucketTicks + (GapSeconds + RebuildTickSeconds + BuildSlackSeconds) * ticksPerSecond);

        /// <summary>True once a new bucket has become final since the build that ended at <paramref name="lastBuildEnd"/>.</summary>
        public static bool NeedsRebuild(long lastBuildEnd, long now, long bucketTicks, double ticksPerSecond)
        {
            long gap = (long)(GapSeconds * ticksPerSecond);
            return FloorDiv(now - gap, bucketTicks) != FloorDiv(lastBuildEnd - gap, bucketTicks);
        }

        public static PerfChartData Build(IReadOnlyList<PerfSample> samples, long start, long end, long bucketTicks, double ticksPerSecond,
            IReadOnlyList<PerfMarker>? markers = null)
        {
            float[]? scratch = null;
            ReadOnlySpan<PerfSample> span = samples switch
            {
                List<PerfSample> list => CollectionsMarshal.AsSpan(list),
                PerfSample[] array => array,
                _ => samples.ToArray()
            };
            return Build(span, start, end, bucketTicks, ticksPerSecond, ref scratch, markers);
        }

        /// <summary>
        /// One pass over the samples. <paramref name="scratch"/> holds the model times for the stats and is kept between
        /// calls (grown when too small), so a long range doesn't make a new array the size of the history each time.
        /// The samples should start at <see cref="CopyFrom"/>; the figures only count <paramref name="start"/> to <paramref name="end"/>.
        /// </summary>
        public static PerfChartData Build(ReadOnlySpan<PerfSample> samples, long start, long end, long bucketTicks, double ticksPerSecond,
            ref float[]? scratch, IReadOnlyList<PerfMarker>? markers = null)
        {
            long b = bucketTicks;
            if (b <= 0 || (end - start) / b > MaxBuckets)
                throw new ArgumentOutOfRangeException(nameof(bucketTicks), bucketTicks, $"A range needs at most {MaxBuckets} buckets.");

            long gap = (long)(GapSeconds * ticksPerSecond);
            long window = Math.Max(1, (long)ticksPerSecond);
            // An interval that crosses the newest bucket's right edge may not have arrived yet: wait a gap for it
            long last = FloorDiv(end - gap, b) - 1;
            long origin = (last + 1) * b;
            long emit0 = FloorDiv(start, b) - LeftPoints;
            long first = emit0 - SmoothRadius;
            int n = (int)Math.Max(0, last - first + 1);
            long firstTick = first * b;

            var count = new double[n];
            var time = new long[n];
            var runStart = new bool[n];
            var p25 = new float[n];
            var p50 = new float[n];
            var p75 = new float[n];
            Array.Fill(p25, float.NaN);
            Array.Fill(p50, float.NaN);
            Array.Fill(p75, float.NaN);

            if (markers != null)
                foreach (var marker in markers)
                    if (marker.Timestamp >= firstTick && marker.Timestamp < origin)
                        runStart[FloorDiv(marker.Timestamp, b) - first] = true;

            if (scratch == null || scratch.Length < samples.Length) scratch = new float[(int)BitOperations.RoundUpToPowerOf2((uint)samples.Length)];
            int inferenceValues = 0;

            // FPS of each whole second of aiming, for the FPS stats
            var fpsWindows = new List<double>();
            long currentWindow = long.MinValue;
            int windowIntervals = 0;
            long windowTicks = 0;
            long statsPrevious = long.MinValue;
            int frames = 0;

            long previous = long.MinValue, previousBucket = 0;
            int skip = 0;
            // Samples arrive in time order, so the bucket and second of the last one usually still apply
            long cachedBucket = 0, cachedBucketStart = long.MaxValue, cachedSecond = 0, cachedSecondStart = long.MaxValue;

            float[] bucketValues = ArrayPool<float>.Shared.Rent(256);
            int bucketCount = 0, bucketIndex = -1;
            try
            {
                foreach (ref readonly var s in samples)
                {
                    if (s.PreviewOnly) continue;
                    long t = s.Timestamp;
                    if (t < cachedBucketStart || t - cachedBucketStart >= b)
                    {
                        cachedBucket = FloorDiv(t, b);
                        cachedBucketStart = cachedBucket * b;
                    }
                    long tBucket = cachedBucket;

                    // Graph: aiming time and frame count per bucket, intervals split at bucket edges
                    if (previous == long.MinValue || t - previous > gap)
                    {
                        skip = RunLeadInIntervals;
                    }
                    else if (t > previous)
                    {
                        if (skip > 0)
                        {
                            skip--;
                        }
                        else if (n > 0)
                        {
                            long endBucket = t == cachedBucketStart ? tBucket - 1 : tBucket;
                            if (endBucket == previousBucket)
                            {
                                if (endBucket >= first && endBucket <= last)
                                {
                                    time[endBucket - first] += t - previous;
                                    count[endBucket - first] += 1.0;
                                }
                            }
                            else
                            {
                                AddInterval(previous, t, b, first, last, count, time);
                            }
                        }
                    }
                    if (t >= previous)
                    {
                        previous = t;
                        previousBucket = tBucket;
                    }

                    bool timed = float.IsFinite(s.InferenceMs) && s.InferenceMs >= 0;
                    if (timed && t >= firstTick && t < origin)
                    {
                        int index = (int)Math.Max(tBucket - first, bucketIndex);
                        if (index != bucketIndex)
                        {
                            if (bucketIndex >= 0) Summarize(bucketValues, bucketCount, bucketIndex, p25, p50, p75);
                            bucketIndex = index;
                            bucketCount = 0;
                        }
                        if (bucketCount == bucketValues.Length)
                        {
                            var bigger = ArrayPool<float>.Shared.Rent(bucketValues.Length * 2);
                            bucketValues.AsSpan(0, bucketCount).CopyTo(bigger);
                            ArrayPool<float>.Shared.Return(bucketValues);
                            bucketValues = bigger;
                        }
                        bucketValues[bucketCount++] = s.InferenceMs;
                    }

                    // Figures: same meaning as before, over start..end only
                    if (t < start || t > end) continue;
                    bool newRun = statsPrevious == long.MinValue || t - statsPrevious > gap;
                    if (!newRun)
                    {
                        long interval = t - statsPrevious;
                        if (t < cachedSecondStart || t - cachedSecondStart >= window)
                        {
                            cachedSecond = FloorDiv(t, window);
                            cachedSecondStart = cachedSecond * window;
                        }
                        long w = cachedSecond;
                        if (w != currentWindow)
                        {
                            AddFpsWindow(fpsWindows, windowIntervals, windowTicks, window, ticksPerSecond);
                            currentWindow = w;
                            windowIntervals = 0;
                            windowTicks = 0;
                        }
                        windowIntervals++;
                        windowTicks += interval;
                    }
                    if (timed) scratch[inferenceValues++] = s.InferenceMs;
                    statsPrevious = t;
                    frames++;
                }
                if (bucketIndex >= 0) Summarize(bucketValues, bucketCount, bucketIndex, p25, p50, p75);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(bucketValues);
            }
            AddFpsWindow(fpsWindows, windowIntervals, windowTicks, window, ticksPerSecond);

            var valid = new bool[n];
            for (int i = 0; i < n; i++) valid[i] = time[i] >= MinBucketCoverage * b;
            int emitFrom = (int)(emit0 - first);

            var fps = new List<PerfPoint[]>();
            var model = new List<PerfPoint[]>();
            foreach (var (from, to) in Runs(n, i => valid[i], runStart))
            {
                if (to < emitFrom) continue;
                var points = new PerfPoint[to - Math.Max(from, emitFrom) + 1];
                for (int i = Math.Max(from, emitFrom), p = 0; i <= to; i++, p++)
                {
                    double counted = 0, weighted = 0;
                    for (int j = Math.Max(from, i - SmoothRadius); j <= Math.Min(to, i + SmoothRadius); j++)
                    {
                        double w = Kernel[Math.Abs(j - i)];
                        counted += w * count[j];
                        weighted += w * time[j];
                    }
                    double v = counted / weighted * ticksPerSecond;
                    points[p] = new PerfPoint(Center(first + i, b), v, v, v);
                }
                fps.Add(points);
            }
            foreach (var (from, to) in Runs(n, i => valid[i] && !float.IsNaN(p50[i]), runStart))
            {
                if (to < emitFrom) continue;
                var points = new PerfPoint[to - Math.Max(from, emitFrom) + 1];
                for (int i = Math.Max(from, emitFrom), p = 0; i <= to; i++, p++)
                {
                    double weighted = 0, mid = 0, low = 0, high = 0;
                    for (int j = Math.Max(from, i - SmoothRadius); j <= Math.Min(to, i + SmoothRadius); j++)
                    {
                        double w = Kernel[Math.Abs(j - i)] * time[j];
                        weighted += w;
                        mid += w * p50[j];
                        low += w * p25[j];
                        high += w * p75[j];
                    }
                    points[p] = new PerfPoint(Center(first + i, b), mid / weighted, low / weighted, high / weighted);
                }
                model.Add(points);
            }

            return new PerfChartData(origin, b, Center(last - SmoothRadius - 1, b),
                new PerfSeriesData(fps, false), new PerfSeriesData(model, true),
                Stats(fpsWindows), SortAndSummarize(scratch.AsSpan(0, inferenceValues)), frames);
        }

        private static long Center(long bucket, long bucketTicks) => bucket * bucketTicks + bucketTicks / 2;

        /// <summary>Adds the interval (a, b] to the buckets it overlaps: its time, and its share of one frame by that time.</summary>
        private static void AddInterval(long a, long t, long b, long first, long last, double[] count, long[] time)
        {
            long from = Math.Max(FloorDiv(a, b), first);
            long to = Math.Min(FloorDiv(t - 1, b), last);
            long length = t - a;
            for (long k = from; k <= to; k++)
            {
                long piece = Math.Min(t, (k + 1) * b) - Math.Max(a, k * b);
                if (piece <= 0) continue;
                time[k - first] += piece;
                count[k - first] += piece / (double)length;
            }
        }

        /// <summary>
        /// Nearest-rank p25, median and p75 of one bucket's model times (reordered in place). Selection instead of a full
        /// sort: the same values, at a fraction of the cost of sorting every bucket.
        /// </summary>
        private static void Summarize(float[] values, int count, int bucket, float[] p25, float[] p50, float[] p75)
        {
            if (count == 0) return;
            var span = values.AsSpan(0, count);
            int mid = PercentileIndex(count, 0.5), low = PercentileIndex(count, BandLow), high = PercentileIndex(count, BandHigh);
            Select(span, mid);
            // Everything left of the median is <= it and everything right is >=, so p25 and p75 are found in those halves
            if (low < mid) Select(span[..mid], low);
            if (high > mid) Select(span[(mid + 1)..], high - mid - 1);
            p25[bucket] = span[low];
            p50[bucket] = span[mid];
            p75[bucket] = span[high];
        }

        /// <summary>Puts the k-th smallest value at index k, smaller or equal ones before it and larger or equal ones after (Hoare quickselect).</summary>
        private static void Select(Span<float> a, int k)
        {
            int lo = 0, hi = a.Length - 1;
            while (hi > lo)
            {
                if (hi - lo < 16)
                {
                    a.Slice(lo, hi - lo + 1).Sort();
                    return;
                }
                int m = lo + ((hi - lo) >> 1);
                if (a[m] < a[lo]) (a[m], a[lo]) = (a[lo], a[m]);
                if (a[hi] < a[lo]) (a[hi], a[lo]) = (a[lo], a[hi]);
                if (a[hi] < a[m]) (a[hi], a[m]) = (a[m], a[hi]);
                float pivot = a[m];
                int i = lo, j = hi;
                while (i <= j)
                {
                    while (a[i] < pivot) i++;
                    while (a[j] > pivot) j--;
                    if (i <= j)
                    {
                        (a[i], a[j]) = (a[j], a[i]);
                        i++;
                        j--;
                    }
                }
                if (k <= j) hi = j;
                else if (k >= i) lo = i;
                else return;
            }
        }

        /// <summary>Maximal stretches of drawable buckets; a marker starts a new one.</summary>
        private static List<(int From, int To)> Runs(int n, Func<int, bool> drawable, bool[] runStart)
        {
            var runs = new List<(int, int)>();
            int from = -1;
            for (int i = 0; i < n; i++)
            {
                if (from >= 0 && (!drawable(i) || runStart[i]))
                {
                    runs.Add((from, i - 1));
                    from = -1;
                }
                if (from < 0 && drawable(i)) from = i;
            }
            if (from >= 0) runs.Add((from, n - 1));
            return runs;
        }

        /// <summary>Floored division: bucket edges stay aligned for negative ticks too.</summary>
        private static long FloorDiv(long a, long b)
        {
            long q = a / b;
            return (a % b != 0 && (a < 0) != (b < 0)) ? q - 1 : q;
        }

        /// <summary>A second with under half a second of frames in it is left out of the FPS stats.</summary>
        private static void AddFpsWindow(List<double> windows, int intervals, long ticks, long window, double ticksPerSecond)
        {
            if (intervals > 0 && ticks > 0 && ticks >= window / 2) windows.Add(intervals * ticksPerSecond / ticks);
        }

        public static PerfStatsLine? Stats(IReadOnlyCollection<double> values)
        {
            if (values.Count == 0) return null;
            var sorted = values.Where(double.IsFinite).ToArray();
            if (sorted.Length == 0) return null;
            Array.Sort(sorted);
            return new PerfStatsLine(sorted[0], sorted.Average(), Percentile(sorted, 0.95), sorted.Length);
        }

        /// <summary>Stats of finite values, sorted in place (no copy: these can be a few hundred thousand frames).</summary>
        private static PerfStatsLine? SortAndSummarize(Span<float> values)
        {
            if (values.Length == 0) return null;
            values.Sort();
            double sum = 0;
            foreach (float v in values) sum += v;
            return new PerfStatsLine(values[0], sum / values.Length, values[PercentileIndex(values.Length, 0.95)], values.Length);
        }

        /// <summary>Nearest-rank percentile of sorted values (p in 0..1).</summary>
        public static double Percentile(IReadOnlyList<double> sorted, double p) =>
            sorted.Count == 0 ? double.NaN : sorted[PercentileIndex(sorted.Count, p)];

        private static int PercentileIndex(int count, double p) => Math.Clamp((int)Math.Ceiling(p * count) - 1, 0, count - 1);

        /// <summary>A round axis top just above <paramref name="value"/> (1, 2, 2.5 or 5 times a power of ten).</summary>
        public static double NiceCeiling(double value)
        {
            if (!double.IsFinite(value) || value <= 0) return 1;
            double power = Math.Pow(10, Math.Floor(Math.Log10(value)));
            foreach (double step in new[] { 1, 2, 2.5, 5, 10 })
                if (step * power >= value) return step * power;
            return 10 * power;
        }

        /// <summary>
        /// CSV of the samples and markers: seconds from <paramref name="origin"/>, the three times in ms, whether the frame was
        /// preview only, the engine, and an event column (markers are rows of their own). Invariant culture.
        /// </summary>
        public static string ToCsv(IReadOnlyList<PerfSample> samples, IReadOnlyList<PerfMarker> markers, long origin, double ticksPerSecond)
        {
            var c = CultureInfo.InvariantCulture;
            var sb = new StringBuilder("seconds,inference_ms,capture_ms,loop_ms,preview_only,engine,event\r\n");
            int m = 0;
            void FlushMarkers(long until)
            {
                for (; m < markers.Count && markers[m].Timestamp <= until; m++)
                    sb.Append(((markers[m].Timestamp - origin) / ticksPerSecond).ToString("0.000", c))
                      .Append(",,,,,,").Append(Quote(markers[m].Text)).Append("\r\n");
            }
            foreach (var s in samples)
            {
                FlushMarkers(s.Timestamp);
                sb.Append(((s.Timestamp - origin) / ticksPerSecond).ToString("0.000", c)).Append(',')
                  .Append(s.InferenceMs.ToString("0.###", c)).Append(',')
                  .Append(s.CaptureMs.ToString("0.###", c)).Append(',')
                  .Append(s.LoopMs.ToString("0.###", c)).Append(',')
                  .Append(s.PreviewOnly ? "1" : "0").Append(',')
                  .Append(PerfHistory.EngineName(s.Engine)).Append(",\r\n");
            }
            FlushMarkers(long.MaxValue);
            return sb.ToString();
        }

        private static string Quote(string text) =>
            text.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
    }
}
