using System;
using System.Collections.Generic;
using System.Linq;

namespace Whales2.Radar
{
    /// <summary>
    /// An audio source the radar can listen to. Game sound is a playback device recorded through WASAPI loopback (what you
    /// hear, at the device's own channel layout: 7.1 when Windows' speaker setup or a virtual surround driver gives 7.1).
    /// An input is a recording device: a capture card's audio, line-in, or a virtual cable.
    /// </summary>
    internal sealed record AudioSource(string Id, string Name, string ShortName, bool Loopback, int Channels, int SampleRate, bool IsDefault)
    {
        /// <summary>"7.1", "stereo", "mono" from the device's shared-mode format (empty when unknown).</summary>
        public string LayoutText => Channels > 0 ? SpeakerLayout.Describe(Channels, SpeakerLayout.MaskFor(Channels, 0)) : "";
    }

    /// <summary>How the channels are read: the device's own layout, or a forced one (when a driver reports none).</summary>
    internal enum ChannelMode { Auto, Stereo, Surround51, Surround71 }

    /// <summary>
    /// Records one audio source and runs <see cref="RadarDetector"/> on it on the recording thread. The UI polls
    /// <see cref="TakeEvents"/> and <see cref="TakeLevel"/>; nothing here touches WPF.
    /// </summary>
    internal sealed class RadarAudio : IDisposable
    {
        private readonly object _gate = new();
        private readonly List<SoundEvent> _events = new();
        private readonly LevelMeter _meter = new();
        private Wasapi.Recorder? _recorder;
        private RadarDetector? _detector;
        private ChannelMode _mode;
        private Func<RadarSettings> _settings = () => new RadarSettings();
        private double _seedReferenceDb = double.NaN;

        /// <summary>True from the first audio block until it stops.</summary>
        public bool Running { get; private set; }
        /// <summary>Why the source stopped or couldn't start (null while fine).</summary>
        public string? Problem { get; private set; }
        /// <summary>"48 kHz · 7.1" once running.</summary>
        public string? FormatText { get; private set; }
        /// <summary>False in stereo: only left/right can be told, so blips stay in the front half.</summary>
        public bool FrontBackKnown { get; private set; } = true;
        public AudioSource? Source { get; private set; }

        /// <summary>Playback devices (for loopback) and recording devices that are on, the default playback device first.</summary>
        public static List<AudioSource> ListSources() =>
            Wasapi.ListEndpoints()
                .Select(e => new AudioSource(e.Id, e.Name, e.ShortName, e.Flow == Wasapi.DataFlow.Render, e.Channels, e.SampleRate, e.IsDefault))
                .OrderByDescending(s => s.IsDefault).ThenByDescending(s => s.Loopback).ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

        /// <summary>Starts listening to <paramref name="source"/> (stopping any earlier one). Problems show in <see cref="Problem"/>.</summary>
        /// <param name="seedReferenceDb">The close level remembered for this device (NaN: none yet), so distances are right from the start.</param>
        public void Start(AudioSource source, ChannelMode mode, Func<RadarSettings> settings, double seedReferenceDb = double.NaN)
        {
            Stop();
            _settings = settings;
            _seedReferenceDb = seedReferenceDb;
            _mode = mode;
            Source = source;
            Problem = null;
            // Each callback carries its recorder: one that was replaced (still opening a slow device when the next one
            // started) must not touch the new one's detector or status
            Wasapi.Recorder? recorder = null;
            recorder = new Wasapi.Recorder(source.Id, source.Loopback,
                format => OnStarted(recorder!, format), (block, count) => OnData(recorder!, block, count), error => OnStopped(recorder!, error));
            lock (_gate)
            {
                _recorder = recorder;
                _events.Clear();
                _meter.Take();   // nothing left over from the previous device
            }
            recorder.Start();
        }

        public void Stop()
        {
            Wasapi.Recorder? recorder;
            lock (_gate)
            {
                recorder = _recorder;
                _recorder = null;
                _detector = null;
                Running = false;
                FormatText = null;
                _meter.Take();
            }
            // Outside the lock: the recording thread takes it in its callbacks while it finishes
            recorder?.Stop();
        }

        /// <summary>The sounds found since the last call.</summary>
        public List<SoundEvent> TakeEvents()
        {
            lock (_gate)
            {
                var copy = new List<SoundEvent>(_events);
                _events.Clear();
                return copy;
            }
        }

        /// <summary>RMS and peak level since the last call (dBFS; about -120 while silent or stopped).</summary>
        public (double RmsDb, double PeakDb) TakeLevel()
        {
            lock (_gate)
            {
                // The detector's own scale when it runs (what the noise floor and close level compare against)
                if (_detector is { DirectionalChannels: >= 2 } detector)
                {
                    _meter.Take();
                    return detector.TakeLevel();
                }
                return _meter.Take();
            }
        }

        /// <summary>The loudness that counts as close right now (dBFS on the detector's scale); NaN while not running.</summary>
        public double LoudReferenceDb
        {
            get { lock (_gate) return _detector?.LoudReferenceDb ?? double.NaN; }
        }

        private void OnStarted(Wasapi.Recorder self, Wasapi.StreamFormat format)
        {
            uint mask = format.ChannelMask;
            uint forced = _mode switch
            {
                ChannelMode.Stereo when format.Channels == 2 => SpeakerLayout.Stereo,
                ChannelMode.Surround51 when format.Channels == 6 => SpeakerLayout.Surround51,
                ChannelMode.Surround71 when format.Channels == 8 => SpeakerLayout.Surround71,
                _ => 0
            };
            if (forced != 0) mask = forced;
            var detector = new RadarDetector(format.SampleRate, format.Channels, mask);
            detector.SeedLoudReference(_seedReferenceDb);
            lock (_gate)
            {
                if (_recorder != self) return;
                _detector = detector;
                FrontBackKnown = detector.FrontBackKnown;
                FormatText = $"{format.SampleRate / 1000.0:0.#} kHz · {SpeakerLayout.Describe(format.Channels, SpeakerLayout.MaskFor(format.Channels, mask))}";
                if (detector.DirectionalChannels < 2)
                    Problem = $"{Source?.Name}: it has {format.Channels} channel{(format.Channels == 1 ? "" : "s")}, so no direction can be told (it needs stereo or surround)";
                Running = true;
            }
        }

        private void OnData(Wasapi.Recorder self, float[] block, int count)
        {
            lock (_gate)
            {
                if (_recorder != self || _detector == null) return;
                var span = block.AsSpan(0, count);
                _meter.Add(span);
                // While no radar is on screen nobody takes the events: keep the newest, so coming back shows what's recent
                try { _detector.Process(span, _settings(), ev => { if (_events.Count >= 256) _events.RemoveAt(0); _events.Add(ev); }); }
                catch { /* a bad block must not stop the recording */ }
            }
        }

        private void OnStopped(Wasapi.Recorder self, string? error)
        {
            lock (_gate)
            {
                if (_recorder != self) return;
                Running = false;
                if (error != null) Problem = $"{Source?.Name ?? "The audio source"} stopped: {error}";
            }
        }

        public void Dispose() => Stop();
    }
}
