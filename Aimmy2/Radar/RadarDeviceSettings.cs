using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Whales2.Radar
{
    /// <summary>
    /// This PC's radar audio choices: the device, game sound or an input, and the channel layout. Kept out of the settings
    /// configs are made from, so loading a config (or a game profile switching configs) never changes your audio device.
    /// Stored in %LOCALAPPDATA%\Whales\radar.json.
    /// </summary>
    internal static class RadarDeviceSettings
    {
        private static readonly object Gate = new();
        private static string? _sourceId, _sourceName;
        private static bool _loopback = true;
        private static ChannelMode _channels = ChannelMode.Auto;
        private static string? _closeLevelId;
        private static double _closeLevelDb = double.NaN;

        internal static string FilePath { get; set; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Whales", "radar.json");

        static RadarDeviceSettings() => Load();

        /// <summary>The chosen device's endpoint id, null for the default playback device.</summary>
        public static string? SourceId { get { lock (Gate) return _sourceId; } }
        /// <summary>Its full name, to find it again if Windows gives it a new id (and to name it while it's unplugged).</summary>
        public static string? SourceName { get { lock (Gate) return _sourceName; } }
        /// <summary>True: game sound (a playback device, recorded through loopback). False: an input device.</summary>
        public static bool Loopback { get { lock (Gate) return _loopback; } }
        public static ChannelMode Channels { get { lock (Gate) return _channels; } }

        public static void SetSource(AudioSource? source, bool loopback)
        {
            lock (Gate)
            {
                _sourceId = source?.Id;
                _sourceName = source?.Name;
                _loopback = loopback;
            }
            Save();
        }

        /// <summary>The close level learnt on <paramref name="id"/> last time, NaN if none (or it was another device).</summary>
        public static double CloseLevelFor(string id)
        {
            lock (Gate) return _closeLevelId == id ? _closeLevelDb : double.NaN;
        }

        /// <summary>Remembers the close level learnt on <paramref name="id"/> (written only when it moved by half a dB or more).</summary>
        public static void SetCloseLevel(string id, double db)
        {
            if (!double.IsFinite(db)) return;
            lock (Gate)
            {
                if (_closeLevelId == id && Math.Abs(_closeLevelDb - db) < 0.5) return;
                _closeLevelId = id;
                _closeLevelDb = db;
            }
            Save();
        }

        public static void SetChannels(ChannelMode mode)
        {
            lock (Gate) _channels = mode;
            Save();
        }

        internal static void Load()
        {
            lock (Gate)
            {
                _sourceId = _sourceName = _closeLevelId = null;
                _closeLevelDb = double.NaN;
                _loopback = true;
                _channels = ChannelMode.Auto;
                try
                {
                    if (!File.Exists(FilePath)) return;
                    using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
                    var root = doc.RootElement;
                    _sourceId = Text(root, "sourceId");
                    _sourceName = Text(root, "sourceName");
                    _loopback = Text(root, "listenTo") != "input";
                    _channels = Enum.TryParse<ChannelMode>(Text(root, "channels"), out var mode) && Enum.IsDefined(mode) ? mode : ChannelMode.Auto;
                    _closeLevelId = Text(root, "closeLevelDevice");
                    _closeLevelDb = double.TryParse(Text(root, "closeLevel"), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var level) && double.IsFinite(level) ? level : double.NaN;
                }
                catch
                {
                    // A damaged file means the defaults (the default playback device), same as no file
                }
            }
        }

        private static string? Text(JsonElement root, string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } s ? s : null;

        private static void Save()
        {
            try
            {
                Dictionary<string, string?> data;
                lock (Gate)
                    data = new()
                    {
                        ["sourceId"] = _sourceId,
                        ["sourceName"] = _sourceName,
                        ["listenTo"] = _loopback ? "game" : "input",
                        ["channels"] = _channels.ToString(),
                        ["closeLevelDevice"] = _closeLevelId,
                        ["closeLevel"] = double.IsFinite(_closeLevelDb) ? _closeLevelDb.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : null
                    };
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                string temp = FilePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temp, FilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                global::Other.LogManager.Log(global::Other.LogManager.LogLevel.Warning, $"Couldn't save the radar's audio device: {ex.Message}");
            }
        }
    }
}
