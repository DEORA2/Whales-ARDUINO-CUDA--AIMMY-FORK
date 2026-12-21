using System;
using System.Collections.Generic;
using System.Linq;

namespace Whales2.Radar
{
    /// <summary>What kind of sound an event most likely was (a heuristic from its level, attack and spectrum).</summary>
    internal enum SoundKind { Sound, Step, Shot }

    /// <summary>
    /// One directional sound. Azimuth is relative to where the player faces: 0 = ahead, +90 = right, ±180 = behind.
    /// In stereo only the left/right part is known, so <see cref="FrontBackKnown"/> is false and the azimuth is in the
    /// front half (-90..90). Distance is 0 (very close, loud) to 1 (far, quiet): how much quieter the sound was than the
    /// loudest sounds heard lately (<paramref name="ReferenceDb"/>), so it doesn't depend on the game's or Windows' volume.
    /// The last four are the shot score's parts and the reference, for tuning.
    /// </summary>
    internal readonly record struct SoundEvent(
        double AzimuthDeg, double Distance, SoundKind Kind, double LevelDb, double Directionality, double ShotScore,
        bool FrontBackKnown, long Timestamp,
        double Brightness = 0, double Sustain = 0, double Attack = 0, double ReferenceDb = 0);

    /// <summary>Which speaker each interleaved channel is, as WAVEFORMATEXTENSIBLE's channel mask says (SPEAKER_* bits).</summary>
    internal static class SpeakerLayout
    {
        public const uint FrontLeft = 0x1, FrontRight = 0x2, FrontCenter = 0x4, LowFrequency = 0x8, BackLeft = 0x10, BackRight = 0x20,
            FrontLeftOfCenter = 0x40, FrontRightOfCenter = 0x80, BackCenter = 0x100, SideLeft = 0x200, SideRight = 0x400;

        /// <summary>Windows' masks for common layouts (KSAUDIO_SPEAKER_*).</summary>
        public const uint Stereo = FrontLeft | FrontRight;
        public const uint Surround51 = FrontLeft | FrontRight | FrontCenter | LowFrequency | BackLeft | BackRight;
        public const uint Surround71 = Surround51 | SideLeft | SideRight;

        /// <summary>The mask to use: the device's, else the usual layout for the channel count (0: unknown, mono).</summary>
        public static uint MaskFor(int channels, uint deviceMask) =>
            deviceMask != 0 && CountBits(deviceMask) == channels ? deviceMask : channels switch
            {
                2 => Stereo,
                4 => FrontLeft | FrontRight | BackLeft | BackRight,
                6 => Surround51,
                8 => Surround71,
                _ => 0
            };

        /// <summary>
        /// Each channel's direction in degrees (0 ahead, +90 right), or NaN for channels without one (LFE, unknown).
        /// ITU-R BS.775 positions; in 5.1 the back pair sits at ±110 (no side pair), in 7.1 the sides at ±90 and backs at ±135.
        /// </summary>
        public static double[] Azimuths(int channels, uint mask)
        {
            var result = new double[channels];
            Array.Fill(result, double.NaN);
            if (mask == 0) return result;
            bool hasSides = (mask & (SideLeft | SideRight)) != 0, hasBacks = (mask & (BackLeft | BackRight)) != 0;
            int channel = 0;
            for (int bit = 0; bit < 18 && channel < channels; bit++)
            {
                uint speaker = 1u << bit;
                if ((mask & speaker) == 0) continue;
                result[channel++] = speaker switch
                {
                    FrontLeft => -30,
                    FrontRight => 30,
                    FrontCenter => 0,
                    FrontLeftOfCenter => -15,
                    FrontRightOfCenter => 15,
                    BackLeft => hasSides ? -135 : -110,
                    BackRight => hasSides ? 135 : 110,
                    BackCenter => 180,
                    SideLeft => hasBacks ? -90 : -110,
                    SideRight => hasBacks ? 90 : 110,
                    _ => double.NaN   // LFE and the top speakers say nothing about the horizontal direction
                };
            }
            return result;
        }

        public static string Describe(int channels, uint mask) => (channels, mask) switch
        {
            (1, _) => "mono",
            (2, _) => "stereo",
            (6, _) => "5.1",
            (8, _) => "7.1",
            _ => $"{channels} channels"
        };

        private static int CountBits(uint v) { int n = 0; while (v != 0) { n += (int)(v & 1); v >>= 1; } return n; }
    }

    /// <summary>A second-order IIR filter (RBJ Audio EQ Cookbook), direct form I, one channel.</summary>
    internal sealed class Biquad
    {
        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _x1, _x2, _y1, _y2;

        private Biquad(double b0, double b1, double b2, double a0, double a1, double a2)
        {
            _b0 = b0 / a0; _b1 = b1 / a0; _b2 = b2 / a0; _a1 = a1 / a0; _a2 = a2 / a0;
        }

        public static Biquad HighPass(double sampleRate, double cutoff, double q = 0.7071)
        {
            double w = 2 * Math.PI * Math.Clamp(cutoff, 1, sampleRate * 0.45) / sampleRate, cos = Math.Cos(w), alpha = Math.Sin(w) / (2 * q);
            return new Biquad((1 + cos) / 2, -(1 + cos), (1 + cos) / 2, 1 + alpha, -2 * cos, 1 - alpha);
        }

        public static Biquad LowPass(double sampleRate, double cutoff, double q = 0.7071)
        {
            double w = 2 * Math.PI * Math.Clamp(cutoff, 1, sampleRate * 0.45) / sampleRate, cos = Math.Cos(w), alpha = Math.Sin(w) / (2 * q);
            return new Biquad((1 - cos) / 2, 1 - cos, (1 - cos) / 2, 1 + alpha, -2 * cos, 1 - alpha);
        }

        public double Process(double x)
        {
            double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1; _x1 = x; _y2 = _y1; _y1 = y;
            // Denormals make IIR filters crawl on long silence
            if (Math.Abs(_y1) < 1e-30) _y1 = 0;
            return y;
        }
    }

    /// <summary>The detector's settings (all live: a change applies to the next audio block).</summary>
    internal sealed record RadarSettings
    {
        /// <summary>Quieter sounds are ignored (dBFS of the event's loudest 5 ms). Games mix quietly: Apex's own gunfire
        /// measures about -50 here, its far sounds -60 to -77.</summary>
        public double NoiseFloorDb { get; init; } = -75;
        /// <summary>0..1: a sound scoring at least this is a shot. In the Apex clip gunfire, bullet cracks and shield hits
        /// scored a median 0.56, other sounds 0.45.</summary>
        public double ShotThreshold { get; init; } = 0.5;
        /// <summary>After a sound, later ones from about the same direction are ignored this long (echo, reverb, a burst).</summary>
        public double SuppressionMs { get; init; } = 300;
        /// <summary>Band-pass applied before detection: footsteps and gunfire live roughly in 150 Hz - 6 kHz.</summary>
        public double LowCutHz { get; init; } = 150;
        public double HighCutHz { get; init; } = 6000;
        /// <summary>How much louder than the recent average a sound must start to count as sudden (dB).</summary>
        public double OnsetDb { get; init; } = 6;
        /// <summary>0..1: sounds spread evenly over the speakers (music, ambience) score low and are ignored below this.</summary>
        public double MinDirectionality { get; init; } = 0.25;
        /// <summary>Ignore sounds right in the middle (in stereo: equally loud left and right), usually your own steps and shots.</summary>
        public bool IgnoreCentered { get; init; } = true;
        public double CenterWidthDeg { get; init; } = 8;
        /// <summary>
        /// How much quieter than the loudest recent sounds a sound is at distance 1 (far), in dB. Measured in an Apex clip
        /// (Firing Range, 60 fps ground truth): close sounds came 0-8 dB below the loudest, mid 8-16, far 16-27.
        /// </summary>
        public double DistanceRangeDb { get; init; } = 28;
    }

    /// <summary>
    /// Finds sudden directional sounds in interleaved multichannel audio. Feed blocks with <see cref="Process"/> (from the
    /// audio thread); it calls back for each event. Steady sound is ignored (only onsets: a frame much louder than the
    /// recent average), and so is sound spread evenly over the speakers. Not thread-safe: one audio thread at a time.
    /// </summary>
    internal sealed class RadarDetector
    {
        private const double FrameMs = 5, EventMs = 40, BackgroundMs = 400;

        public int SampleRate { get; }
        public int Channels { get; }
        public bool FrontBackKnown { get; }
        /// <summary>Stereo: left/right from loudness only. Multichannel: an energy vector over the speaker directions.</summary>
        public bool Stereo => _active.Length == 2 && FrontBackKnown == false;

        private readonly double[] _azimuth;     // per channel, NaN = not used for direction
        private readonly int[] _active;         // channels with a direction
        private readonly int[] _ring;           // the same, clockwise from behind-left (neighbours are adjacent speakers)
        private readonly (double X, double Y)[] _unit;
        private Biquad[] _hp, _lp;
        private Biquad _bandLow, _bandHigh;     // the mono sum split for the spectrum features
        private double _builtLowCut, _builtHighCut;

        private readonly int _frameSamples, _eventFrames;
        private int _frameFill;
        private readonly double[] _frameEnergy;   // per channel, this 5 ms frame
        private double _frameLowEnergy, _frameHighEnergy, _framePeak;
        private double _background = 1e-9;       // running mean of the frame energy
        private double _previousEnergy = 1e-9;
        private int _framesSeen;                  // the first BackgroundMs only learn the background (no onsets yet)

        // The event being measured (its first 40 ms)
        private int _eventLeft = -1;
        private readonly double[] _eventEnergy;
        private double _eventLow, _eventHigh, _eventPeakFrame, _eventAttack, _eventPeakSample, _eventEarly, _eventLate;
        private long _eventStart;

        private readonly List<(double Azimuth, long Until)> _suppressed = new();
        private long _samplesSeen;

        // What counts as close: the loudest sounds heard lately (your own gunfire, a fight next to you). Each sound louder
        // than it pulls it halfway up (one odd blast moves it half as far); it sinks back slowly while things are quieter.
        private const double ReferenceRise = 0.5, ReferenceFallDbPerSecond = 0.04;
        private double _loudRef = double.NaN;

        // The level the detector judges (band-passed 5 ms frames summed over the speakers), for the meter: the noise floor
        // and the close level are on this scale too
        private double _meterSum, _meterMax;
        private int _meterFrames;

        /// <summary>Mean and loudest frame since the last call (dBFS on the detector's scale); -120 when silent.</summary>
        public (double MeanDb, double MaxDb) TakeLevel()
        {
            var level = _meterFrames > 0
                ? (10 * Math.Log10(_meterSum / _meterFrames + 1e-12), 10 * Math.Log10(_meterMax + 1e-12))
                : (-120.0, -120.0);
            _meterSum = _meterMax = 0;
            _meterFrames = 0;
            return level;
        }

        /// <summary>The loudness of "right next to you" now (dBFS of a 5 ms frame); NaN before the first sound.</summary>
        public double LoudReferenceDb => _loudRef;

        /// <summary>Starts from a level remembered from earlier (the same device), so the first sounds aren't all "close".</summary>
        public void SeedLoudReference(double db)
        {
            if (double.IsFinite(db) && db < 0 && db > -150) _loudRef = db;
        }

        public RadarDetector(int sampleRate, int channels, uint channelMask)
        {
            SampleRate = sampleRate;
            Channels = channels;
            uint mask = SpeakerLayout.MaskFor(channels, channelMask);
            _azimuth = SpeakerLayout.Azimuths(channels, mask);
            var active = new List<int>();
            for (int c = 0; c < channels; c++) if (!double.IsNaN(_azimuth[c])) active.Add(c);
            _active = active.ToArray();
            _ring = active.OrderBy(c => _azimuth[c]).ToArray();
            _unit = new (double, double)[channels];
            foreach (int c in _active)
            {
                double a = _azimuth[c] * Math.PI / 180;
                _unit[c] = (Math.Sin(a), Math.Cos(a));
            }
            // Front/back is only known when some speaker sits behind the listener
            bool behind = false;
            foreach (int c in _active) behind |= Math.Abs(_azimuth[c]) > 90;
            FrontBackKnown = behind;

            _frameSamples = Math.Max(1, (int)(sampleRate * FrameMs / 1000));
            _eventFrames = (int)(EventMs / FrameMs);
            _frameEnergy = new double[channels];
            _eventEnergy = new double[channels];
            _hp = Array.Empty<Biquad>(); _lp = Array.Empty<Biquad>();
            _bandLow = Biquad.LowPass(sampleRate, 400); _bandHigh = Biquad.HighPass(sampleRate, 2500);
        }

        /// <summary>Directional channels found (0 or 1: no direction can be told).</summary>
        public int DirectionalChannels => _active.Length;

        private void EnsureFilters(RadarSettings s)
        {
            if (_hp.Length == Channels && _builtLowCut == s.LowCutHz && _builtHighCut == s.HighCutHz) return;
            _hp = new Biquad[Channels]; _lp = new Biquad[Channels];
            for (int c = 0; c < Channels; c++)
            {
                _hp[c] = Biquad.HighPass(SampleRate, s.LowCutHz);
                _lp[c] = Biquad.LowPass(SampleRate, Math.Max(s.HighCutHz, s.LowCutHz + 50));
            }
            _builtLowCut = s.LowCutHz; _builtHighCut = s.HighCutHz;
        }

        /// <summary>Analyses interleaved float samples (-1..1); <paramref name="onEvent"/> gets each sound found.</summary>
        public void Process(ReadOnlySpan<float> interleaved, RadarSettings s, Action<SoundEvent> onEvent)
        {
            if (_active.Length < 2) return;   // mono: nothing to tell direction from
            EnsureFilters(s);
            int frames = interleaved.Length / Channels;
            for (int i = 0; i < frames; i++)
            {
                double mono = 0;
                for (int k = 0; k < _active.Length; k++)
                {
                    int c = _active[k];
                    double x = _lp[c].Process(_hp[c].Process(interleaved[i * Channels + c]));
                    _frameEnergy[c] += x * x;
                    mono += x;
                    double ax = Math.Abs(x);
                    if (ax > _framePeak) _framePeak = ax;
                }
                mono /= _active.Length;
                double lo = _bandLow.Process(mono), hi = _bandHigh.Process(mono);
                _frameLowEnergy += lo * lo;
                _frameHighEnergy += hi * hi;
                _samplesSeen++;
                if (++_frameFill >= _frameSamples) EndFrame(s, onEvent);
            }
        }

        private void EndFrame(RadarSettings s, Action<SoundEvent> onEvent)
        {
            double total = 0;
            foreach (int c in _active) total += _frameEnergy[c];
            // Summed over the speakers (not averaged), so a sound's level doesn't depend on how many speakers carry it
            double energy = total / _frameFill;
            double db = 10 * Math.Log10(energy + 1e-12);
            bool learning = ++_framesSeen * FrameMs < BackgroundMs;
            _meterSum += energy;
            if (energy > _meterMax) _meterMax = energy;
            _meterFrames++;

            if (_eventLeft > 0)
            {
                // Measuring an event: add this frame (and how it carries on: a gunshot rings, a step stops)
                int index = _eventFrames - _eventLeft;
                if (index < _eventFrames / 4) _eventEarly += energy;
                else if (index >= _eventFrames * 3 / 4) _eventLate += energy;
                foreach (int c in _active) _eventEnergy[c] += _frameEnergy[c];
                _eventLow += _frameLowEnergy; _eventHigh += _frameHighEnergy;
                if (energy > _eventPeakFrame) _eventPeakFrame = energy;
                if (_framePeak > _eventPeakSample) _eventPeakSample = _framePeak;
                if (--_eventLeft == 0) FinishEvent(s, onEvent);
            }
            else
            {
                // A sudden sound: well above the recent average, rising, and above the noise floor
                double ratio = energy / Math.Max(_background, 1e-12);
                bool onset = !learning && db > s.NoiseFloorDb && ratio >= Math.Pow(10, s.OnsetDb / 10) && energy > _previousEnergy * 1.5;
                if (onset)
                {
                    _eventLeft = _eventFrames;
                    Array.Clear(_eventEnergy);
                    foreach (int c in _active) _eventEnergy[c] = _frameEnergy[c];
                    _eventLow = _frameLowEnergy; _eventHigh = _frameHighEnergy;
                    _eventPeakFrame = energy;
                    _eventPeakSample = _framePeak;
                    _eventAttack = ratio;
                    _eventEarly = energy;
                    _eventLate = 0;
                    _eventStart = _samplesSeen;
                }
            }

            if (!double.IsNaN(_loudRef))
                _loudRef = Math.Max(_loudRef - ReferenceFallDbPerSecond * FrameMs / 1000, s.NoiseFloorDb + s.DistanceRangeDb);

            // The background follows the level slowly (and not during an event, which would hide the next one); while
            // learning it starts from the first frames instead of silence
            if (learning)
                _background = _framesSeen == 1 ? energy : _background + 0.2 * (energy - _background);
            else if (_eventLeft <= 0)
            {
                double alpha = FrameMs / BackgroundMs;
                _background += alpha * (energy - _background);
            }
            _previousEnergy = energy;
            Array.Clear(_frameEnergy);
            _frameLowEnergy = _frameHighEnergy = _framePeak = 0;
            _frameFill = 0;
        }

        private void FinishEvent(RadarSettings s, Action<SoundEvent> onEvent)
        {
            _eventLeft = -1;
            double sum = 0, vx = 0, vy = 0;
            foreach (int c in _active) sum += _eventEnergy[c];
            if (sum <= 0) return;
            // The energy vector of what's above the quietest speaker: sound spread over every speaker (ambience, your own
            // non-positional sounds) cancels out, and a partly spread sound isn't pulled forward by the front speakers
            // (Windows' layouts have more of them in front). A sound in one or two speakers is unchanged.
            double even = double.MaxValue;
            foreach (int c in _active) even = Math.Min(even, _eventEnergy[c]);
            foreach (int c in _active)
            {
                double e = _eventEnergy[c] - even;
                vx += e * _unit[c].X;
                vy += e * _unit[c].Y;
            }

            double azimuth, directionality;
            if (!FrontBackKnown)
            {
                // Stereo (or front-only speakers): the left/right balance. Equal-power panning puts a source at pan angle
                // phi with L = cos(phi), R = sin(phi): the energy balance p = R - L (normalised) = -cos(2 phi), so
                // phi = acos(-p) / 2, mapped from 0..90 degrees of pan to -90 (left) .. +90 (right)
                double left = 0, right = 0;
                foreach (int c in _active)
                {
                    if (_azimuth[c] < 0) left += _eventEnergy[c];
                    else if (_azimuth[c] > 0) right += _eventEnergy[c];
                    else { left += _eventEnergy[c] / 2; right += _eventEnergy[c] / 2; }
                }
                double p = (right - left) / Math.Max(right + left, 1e-12);
                double phi = Math.Acos(Math.Clamp(-p, -1, 1)) / 2;
                azimuth = (phi / (Math.PI / 4) - 1) * 90;
                directionality = Math.Abs(p);
            }
            else
            {
                azimuth = Math.Atan2(vx, vy) * 180 / Math.PI;
                directionality = Math.Sqrt(vx * vx + vy * vy) / sum;
                // Games place a sound between the two speakers around it. When nearly all of it is in one neighbouring
                // pair, undo that pan (equal-power law: tan(t * 90 deg) = sqrt(E2 / E1)) instead of averaging energies,
                // which leans towards the louder speaker of a wide pair (5.1's back pair is 140 degrees apart)
                if (PairPan(even) is double pairAzimuth) azimuth = pairAzimuth;
            }

            double peakDb = 10 * Math.Log10(_eventPeakFrame + 1e-12);
            // Every sound above the floor sets the scale, also the ones not shown (your own gunfire, which is centred or
            // spread): the loudest recent sounds are "close". Never below floor + range, so a quiet start isn't all close
            double lowest = s.NoiseFloorDb + s.DistanceRangeDb;
            if (double.IsNaN(_loudRef)) _loudRef = Math.Max(peakDb, lowest);
            else if (peakDb > _loudRef) _loudRef += ReferenceRise * (peakDb - _loudRef);
            _loudRef = Math.Max(_loudRef, lowest);
            double range = Math.Max(3, s.DistanceRangeDb);
            double below = _loudRef - peakDb;

            // Stereo can't tell a sound ahead from one panned to the middle; there the balance itself is the test
            if (directionality < s.MinDirectionality && FrontBackKnown) return;
            // Stereo: a sound equally loud in both ears is usually your own (games play it without direction). With surround
            // speakers your own sounds are spread over all of them and the directionality test above drops them, so a sound
            // straight ahead still shows.
            if (s.IgnoreCentered && !FrontBackKnown && Math.Abs(azimuth) < s.CenterWidthDeg) return;

            long now = _eventStart;
            long suppressSamples = (long)(s.SuppressionMs * SampleRate / 1000);
            _suppressed.RemoveAll(x => x.Until <= now);
            foreach (var (az, _) in _suppressed)
                if (AngleBetween(az, azimuth) < 25) return;
            _suppressed.Add((azimuth, now + suppressSamples));

            // Shot score: loud, broadband (much above 2.5 kHz), ringing on (a gunshot's tail) and a hard attack. Steps are
            // quieter, darker and stop within a few tens of milliseconds.
            double loudness = Math.Clamp(1 - below / range, 0, 1);
            double attack = Math.Clamp(10 * Math.Log10(Math.Max(_eventAttack, 1)) / 24, 0, 1);
            double bands = _eventLow + _eventHigh;
            double brightness = bands > 0 ? _eventHigh / bands : 0;
            double sustain = Math.Clamp(_eventLate / Math.Max(_eventEarly, 1e-12), 0, 1);
            double shotScore = Math.Clamp(0.4 * loudness + 0.25 * brightness + 0.25 * sustain + 0.1 * attack, 0, 1);
            var kind = shotScore >= s.ShotThreshold ? SoundKind.Shot
                     : sustain < 0.3 && loudness < 0.75 ? SoundKind.Step
                     : SoundKind.Sound;

            double distance = Math.Clamp(below / range, 0.05, 1);
            onEvent(new SoundEvent(azimuth, distance, kind, peakDb, directionality, shotScore, FrontBackKnown,
                System.Diagnostics.Stopwatch.GetTimestamp(), brightness, sustain, attack, _loudRef));
        }

        /// <summary>
        /// The direction from the loudest neighbouring speaker pair when it carries at least 70% of the energy above
        /// <paramref name="floor"/> (the quietest speaker); null otherwise (spread over more speakers: the energy vector).
        /// </summary>
        private double? PairPan(double floor)
        {
            if (_ring.Length < 3) return null;
            double total = 0;
            foreach (int c in _ring) total += _eventEnergy[c] - floor;
            if (total <= 0) return null;
            int best = -1;
            double bestEnergy = 0;
            for (int i = 0; i < _ring.Length; i++)
            {
                double pair = _eventEnergy[_ring[i]] + _eventEnergy[_ring[(i + 1) % _ring.Length]] - 2 * floor;
                if (pair > bestEnergy) { bestEnergy = pair; best = i; }
            }
            if (best < 0 || bestEnergy < 0.7 * total) return null;
            int c1 = _ring[best], c2 = _ring[(best + 1) % _ring.Length];
            double e1 = Math.Max(_eventEnergy[c1] - floor, 0), e2 = Math.Max(_eventEnergy[c2] - floor, 0);
            double span = (_azimuth[c2] - _azimuth[c1] + 360) % 360;
            if (span <= 0 || span >= 180) return null;
            double t = Math.Atan2(Math.Sqrt(e2), Math.Sqrt(e1)) / (Math.PI / 2);
            double az = _azimuth[c1] + t * span;
            return az > 180 ? az - 360 : az;
        }

        /// <summary>Smallest angle between two directions, 0..180.</summary>
        public static double AngleBetween(double a, double b)
        {
            double d = Math.Abs(a - b) % 360;
            return d > 180 ? 360 - d : d;
        }
    }

    /// <summary>RMS and peak level of the incoming audio (dBFS), over a short window, for the meter.</summary>
    internal sealed class LevelMeter
    {
        private double _sum, _peak;
        private long _count;

        public void Add(ReadOnlySpan<float> samples)
        {
            foreach (float x in samples)
            {
                _sum += x * x;
                double a = Math.Abs(x);
                if (a > _peak) _peak = a;
            }
            _count += samples.Length;
        }

        /// <summary>The level since the last call (and starts a new window). -120 when silent.</summary>
        public (double RmsDb, double PeakDb) Take()
        {
            double rms = _count > 0 ? Math.Sqrt(_sum / _count) : 0;
            var result = (20 * Math.Log10(rms + 1e-6), 20 * Math.Log10(_peak + 1e-6));
            _sum = 0; _peak = 0; _count = 0;
            return result;
        }
    }
}
