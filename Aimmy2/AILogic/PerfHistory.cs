using System.Diagnostics;

namespace Whales2.AILogic
{
    internal enum PerfEngine : byte { None, Cpu, Cuda, CudaGraphs, TensorRt, DirectML }

    /// <summary>One frame the model checked. Times are milliseconds; <see cref="Timestamp"/> is in Stopwatch ticks.</summary>
    internal struct PerfSample
    {
        public long Timestamp;
        public float InferenceMs;
        /// <summary>Copying and converting the captured picture (not the wait for the screen to change).</summary>
        public float CaptureMs;
        /// <summary>The whole loop iteration for this frame, including the wait for a new screen frame.</summary>
        public float LoopMs;
        /// <summary>Run only for Home's live view (not aiming): capped at ~15 a second, so left out of the speed graphs.</summary>
        public bool PreviewOnly;
        public PerfEngine Engine;
    }

    internal readonly record struct PerfMarker(long Timestamp, string Text);

    /// <summary>
    /// Fixed-size ring of samples, written without locks from the AI loop. A writer claims a slot with Interlocked,
    /// invalidates it, writes, then stamps it with its sequence number; a reader only keeps a slot whose stamp was the
    /// expected one before and after copying it, so a sample being overwritten is skipped, never torn.
    /// </summary>
    internal sealed class PerfRing
    {
        private struct Slot
        {
            public long Stamp;   // sequence number + 1 once written, 0 while being written
            public PerfSample Sample;
        }

        private readonly Slot[] _slots;
        private readonly long _mask;
        private long _next;

        public PerfRing(int capacityPowerOfTwo)
        {
            if (capacityPowerOfTwo <= 0 || (capacityPowerOfTwo & (capacityPowerOfTwo - 1)) != 0)
                throw new ArgumentException("Capacity must be a power of two.", nameof(capacityPowerOfTwo));
            _slots = new Slot[capacityPowerOfTwo];
            _mask = capacityPowerOfTwo - 1;
        }

        public int Capacity => _slots.Length;

        /// <summary>Samples written so far (including ones already overwritten).</summary>
        public long Written => Volatile.Read(ref _next);

        public void Add(in PerfSample sample)
        {
            long sequence = Interlocked.Increment(ref _next) - 1;
            ref Slot slot = ref _slots[sequence & _mask];
            Interlocked.Exchange(ref slot.Stamp, 0);
            slot.Sample = sample;
            Volatile.Write(ref slot.Stamp, sequence + 1);
        }

        /// <summary>
        /// Appends the samples with Timestamp >= <paramref name="fromTimestamp"/>, oldest first. Walks back from the newest
        /// and stops at the first older sample, so the cost follows the range asked for, not the ring size.
        /// Returns false when the ring has wrapped inside the range: older samples of it were overwritten, so the copy
        /// starts later than asked (at the oldest sample kept).
        /// </summary>
        public bool CopySince(long fromTimestamp, List<PerfSample> into)
        {
            long newest = Volatile.Read(ref _next) - 1;
            long oldest = Math.Max(0, newest - _slots.Length + 1);
            int start = into.Count;
            bool complete = oldest == 0;
            for (long sequence = newest; sequence >= oldest; sequence--)
            {
                if (!TryRead(sequence, out var sample)) continue;
                if (sample.Timestamp < fromTimestamp)
                {
                    complete = true;
                    break;
                }
                into.Add(sample);
            }
            into.Reverse(start, into.Count - start);
            return complete;
        }

        private bool TryRead(long sequence, out PerfSample sample)
        {
            ref Slot slot = ref _slots[sequence & _mask];
            long before = Volatile.Read(ref slot.Stamp);
            sample = slot.Sample;
            Interlocked.MemoryBarrier();
            long after = Volatile.Read(ref slot.Stamp);
            return before == sequence + 1 && after == before;
        }
    }

    /// <summary>
    /// Frame history for the Performance page. Static, so it outlives AIManager, which is recreated on every model,
    /// image size, graphics card and engine change. 2^19 samples is 15 minutes at up to 580 frames a second (16 MB),
    /// so 360 to 540 Hz screens get the whole 15 minute range; above that the page says how far back it goes.
    /// </summary>
    internal static class PerfHistory
    {
        public static readonly PerfRing Frames = new(1 << 19);

        private static readonly object MarkerGate = new();
        private static readonly List<PerfMarker> Markers = new();
        private const int MaxMarkers = 512;

        public static void Record(float inferenceMs, float captureMs, float loopMs, bool previewOnly, PerfEngine engine) =>
            Frames.Add(new PerfSample
            {
                Timestamp = Stopwatch.GetTimestamp(),
                InferenceMs = inferenceMs,
                CaptureMs = captureMs,
                LoopMs = loopMs,
                PreviewOnly = previewOnly,
                Engine = engine
            });

        /// <summary>An event to show on the graphs (model loaded, engine changed).</summary>
        public static void Mark(string text)
        {
            lock (MarkerGate)
            {
                Markers.Add(new PerfMarker(Stopwatch.GetTimestamp(), text));
                if (Markers.Count > MaxMarkers) Markers.RemoveRange(0, Markers.Count - MaxMarkers);
            }
        }

        public static List<PerfMarker> MarkersSince(long fromTimestamp)
        {
            lock (MarkerGate) return Markers.Where(m => m.Timestamp >= fromTimestamp).ToList();
        }

        public static PerfEngine EngineOf(string provider, bool cudaGraphs) => provider switch
        {
            "CUDA" => cudaGraphs ? PerfEngine.CudaGraphs : PerfEngine.Cuda,
            "TensorRT" => PerfEngine.TensorRt,
            "DirectML" => PerfEngine.DirectML,
            "CPU" => PerfEngine.Cpu,
            _ => PerfEngine.None
        };

        public static string EngineName(PerfEngine engine) => engine switch
        {
            PerfEngine.Cpu => "CPU",
            PerfEngine.Cuda => "CUDA",
            PerfEngine.CudaGraphs => "CUDA graphs",
            PerfEngine.TensorRt => "TensorRT",
            PerfEngine.DirectML => "DirectML",
            _ => ""
        };
    }
}
