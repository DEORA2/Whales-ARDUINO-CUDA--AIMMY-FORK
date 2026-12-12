using System.IO;
using System.Text.Json;

namespace Whales2.Other
{
    /// <summary>
    /// This PC's engine choices: which graphics card runs the model and, in the CUDA build, CUDA or TensorRT.
    /// They're kept out of the settings files configs are made from (sliders and dropdowns), so loading someone's
    /// config never switches your graphics card. Stored in %LOCALAPPDATA%\Whales\engine.json.
    /// </summary>
    internal static class EngineSettings
    {
        public const string EngineCuda = "CUDA";
        public const string EngineTensorRt = "TensorRT";

        private static readonly object Gate = new();
        private static string? _directMLAdapter, _cudaDevice;
        private static string _engine = EngineCuda;

        /// <summary>Where the choices are saved. Settable so tests can use a scratch file.</summary>
        internal static string FilePath { get; set; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Whales", "engine.json");

        static EngineSettings() => Load();

        /// <summary>The chosen graphics card of this build (a <see cref="Whales2.AILogic.GpuKey"/>), null for automatic.</summary>
        public static string? GpuKey
        {
            get { lock (Gate) return AppInfo.IsDirectML ? _directMLAdapter : _cudaDevice; }
            set
            {
                lock (Gate)
                {
                    if (AppInfo.IsDirectML) _directMLAdapter = value;
                    else _cudaDevice = value;
                }
                Save();
            }
        }

        /// <summary>CUDA build: "CUDA" or "TensorRT".</summary>
        public static string Engine
        {
            get { lock (Gate) return _engine; }
            set
            {
                lock (Gate) _engine = value == EngineTensorRt ? EngineTensorRt : EngineCuda;
                Save();
            }
        }

        public static bool UseTensorRt => !AppInfo.IsDirectML && Engine == EngineTensorRt;

        internal static void Load()
        {
            lock (Gate)
            {
                _directMLAdapter = _cudaDevice = null;
                _engine = EngineCuda;
                try
                {
                    if (!File.Exists(FilePath)) return;
                    using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
                    var root = doc.RootElement;
                    _directMLAdapter = Text(root, "directmlAdapter");
                    _cudaDevice = Text(root, "cudaDevice");
                    _engine = Text(root, "engine") == EngineTensorRt ? EngineTensorRt : EngineCuda;
                }
                catch
                {
                    // A damaged file means automatic choices, same as no file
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
                    data = new() { ["directmlAdapter"] = _directMLAdapter, ["cudaDevice"] = _cudaDevice, ["engine"] = _engine };
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                string temp = FilePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temp, FilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                global::Other.LogManager.Log(global::Other.LogManager.LogLevel.Warning, $"Couldn't save the engine choice: {ex.Message}");
            }
        }
    }
}
