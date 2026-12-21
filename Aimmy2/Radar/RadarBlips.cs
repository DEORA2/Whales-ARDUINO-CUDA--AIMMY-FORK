using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Whales2.Radar
{
    /// <summary>
    /// A sound on the radar. A source that keeps making sounds (steps, a burst of fire) moves the same blip, leaving a
    /// short trail, instead of piling up new ones. Times are Stopwatch timestamps.
    /// </summary>
    internal sealed class Blip
    {
        public double Azimuth { get; set; }
        public double Distance { get; set; }
        public SoundKind Kind { get; set; }
        public double LevelDb { get; set; }
        public bool FrontBackKnown { get; set; }
        /// <summary>When the latest sound of this blip was heard (its fade starts here).</summary>
        public long Heard { get; set; }
        /// <summary>When it first appeared (the ping animation).</summary>
        public long Born { get; init; }
        /// <summary>How many sounds it is made of (repeats from the same place).</summary>
        public int Count { get; set; } = 1;
        /// <summary>Earlier positions, oldest first.</summary>
        public List<(double Azimuth, double Distance)> Trail { get; } = new();

        public double AgeSeconds(long now) => (now - Heard) / (double)Stopwatch.Frequency;
        public double SinceBornSeconds(long now) => (now - Born) / (double)Stopwatch.Frequency;
    }

    /// <summary>The blips on screen: sounds go in, old blips fade out. UI thread only.</summary>
    internal sealed class RadarBlips
    {
        private const double MergeDegrees = 22, MergeSeconds = 1.2, MaxTrail = 6;
        private readonly List<Blip> _blips = new();

        public IReadOnlyList<Blip> Items => _blips;
        public long LastHeard { get; private set; }

        /// <summary>Adds the sounds; a sound near a recent blip of the same kind moves that blip instead.</summary>
        public void Add(IEnumerable<SoundEvent> events)
        {
            foreach (var e in events)
            {
                Blip? near = null;
                double best = double.MaxValue;
                foreach (var b in _blips)
                {
                    if (b.Kind != e.Kind || b.AgeSeconds(e.Timestamp) > MergeSeconds) continue;
                    double angle = RadarDetector.AngleBetween(b.Azimuth, e.AzimuthDeg);
                    if (angle < MergeDegrees && angle < best) { best = angle; near = b; }
                }
                if (near != null)
                {
                    near.Trail.Add((near.Azimuth, near.Distance));
                    if (near.Trail.Count > MaxTrail) near.Trail.RemoveAt(0);
                    near.Azimuth = e.AzimuthDeg;
                    near.Distance = e.Distance;
                    near.LevelDb = e.LevelDb;
                    near.Heard = e.Timestamp;
                    near.Count++;
                }
                else
                {
                    _blips.Add(new Blip
                    {
                        Azimuth = e.AzimuthDeg, Distance = e.Distance, Kind = e.Kind, LevelDb = e.LevelDb,
                        FrontBackKnown = e.FrontBackKnown, Heard = e.Timestamp, Born = e.Timestamp
                    });
                    if (_blips.Count > 64) _blips.RemoveAt(0);
                }
                LastHeard = e.Timestamp;
            }
        }

        /// <summary>Drops blips that have fully faded.</summary>
        public void Expire(long now, double fadeSeconds) => _blips.RemoveAll(b => b.AgeSeconds(now) > fadeSeconds);

        public void Clear() => _blips.Clear();
    }

    /// <summary>Ready-made detector settings for common situations; Custom keeps whatever the sliders say.</summary>
    internal static class RadarPresets
    {
        public const string Custom = "Custom";

        public sealed record Preset(string Name, string Description, double NoiseFloorDb, double OnsetDb, double ShotThreshold,
            double SuppressionMs, double LowCutHz, double HighCutHz);

        public static readonly Preset[] All =
        {
            new("Balanced", "Steps and gunfire, the defaults", -75, 6, 0.5, 300, 150, 6000),
            new("Footsteps", "Quiet, short sounds in the step range; gunfire still shows", -80, 5, 0.6, 250, 120, 4000),
            new("Gunfire", "Clear shots only, ignores most movement", -70, 8, 0.45, 400, 300, 9000),
            new("Everything", "Every sudden sound, wide frequency range", -85, 4, 0.55, 180, 60, 12000),
            new("Loud game", "For games (or volume settings) with loud, busy mixes", -60, 9, 0.55, 350, 200, 7000),
        };

        public static readonly string[] Names = BuildNames();

        private static string[] BuildNames()
        {
            var names = new string[All.Length + 1];
            names[0] = Custom;
            for (int i = 0; i < All.Length; i++) names[i + 1] = All[i].Name;
            return names;
        }
    }
}
