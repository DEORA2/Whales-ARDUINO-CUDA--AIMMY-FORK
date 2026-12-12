using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Vortice.DXGI;
using Whales2.AILogic;

namespace Whales2.Other
{
    /// <summary>
    /// One reading of the graphics card the model runs on. Null fields aren't available for this card.
    /// <see cref="MemoryUsed"/> is the whole card; <see cref="ProcessMemory"/> is only Whales' own use (DXGI's figure).
    /// </summary>
    internal sealed record GpuReading(
        string Name,
        double? LoadPercent,
        string? LoadSource,
        ulong? MemoryUsed,
        ulong? MemoryTotal,
        double? TemperatureC,
        double? PowerWatts,
        ulong? ProcessMemory,
        ulong? ProcessBudget,
        DateTime TimeUtc);

    /// <summary>
    /// Reads the card in use about once a second on a background timer (never on the UI thread). NVIDIA cards through
    /// NVML (nvml.dll, installed with the driver): load, memory, temperature and power. Any card: Whales' own video
    /// memory through DXGI, and load and memory through Windows' "GPU Engine" / "GPU Adapter Memory" counters when NVML
    /// can't read it. Only polls while a model runs or something asked for readings recently, so an idle laptop GPU can sleep.
    /// </summary>
    internal static class GpuMonitor
    {
        /// <summary>The card to read: set by the app (the card the model runs on, else the chosen one).</summary>
        public static Func<GpuTarget?>? Target;
        /// <summary>Keep polling without being asked (e.g. while a model runs).</summary>
        public static Func<bool>? KeepPolling;

        private static Timer? _timer;
        private static int _busy;
        private static long _demandUntil;
        private static GpuReader? _reader;
        private static volatile GpuReading? _latest;

        public static GpuReading? Latest => _latest;

        public static void Start()
        {
            if (_timer != null) return;
            _reader = new GpuReader();
            _timer = new Timer(_ => Poll(), null, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1));
        }

        public static void Stop()
        {
            _timer?.Dispose();
            _timer = null;
            // Let a poll in progress finish before NVML is shut down
            for (int i = 0; i < 50 && Volatile.Read(ref _busy) != 0; i++) Thread.Sleep(20);
            _reader?.Dispose();
            _reader = null;
        }

        /// <summary>Someone is looking at the readings: keep them fresh for the next few seconds.</summary>
        public static void Demand(double seconds = 6)
        {
            long until = Environment.TickCount64 + (long)(seconds * 1000);
            if (until > Interlocked.Read(ref _demandUntil)) Interlocked.Exchange(ref _demandUntil, until);
        }

        private static void Poll()
        {
            if (Interlocked.Exchange(ref _busy, 1) != 0) return;
            try
            {
                bool demanded = Environment.TickCount64 < Interlocked.Read(ref _demandUntil);
                if (!(demanded || (KeepPolling?.Invoke() ?? false)) || _reader == null) return;
                var target = Target?.Invoke();
                // Windows' counters cost tens of ms a read: only while someone is looking, not all through a game
                _latest = target == null ? null : _reader.Read(target, useCounters: demanded);
            }
            catch (Exception ex)
            {
                global::Other.LogManager.Log(global::Other.LogManager.LogLevel.Warning, $"GPU readout failed: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        }
    }

    /// <summary>Reads one card. Not thread-safe: one poller uses it.</summary>
    internal sealed class GpuReader : IDisposable
    {
        private readonly NvmlReader _nvml = new();
        private readonly PdhGpuCounters _pdh = new();
        private IDXGIFactory4? _factory;
        private IDXGIAdapter3? _adapter;
        private long _adapterLuid;

        public GpuReading Read(GpuTarget target, bool useCounters = true)
        {
            NvmlReader.Values? nv = target.Nvidia ? _nvml.Read(target) : null;
            var (processUsed, processBudget) = ProcessMemory(target.Luid);

            double? load = nv?.LoadPercent;
            string? loadSource = load != null ? "NVML" : null;
            ulong? used = nv?.MemoryUsed;
            ulong? total = nv?.MemoryTotal;
            if (useCounters && target.Luid is long luid && (load == null || used == null))
            {
                var counters = _pdh.Read(luid);
                if (load == null && counters.LoadPercent != null) { load = counters.LoadPercent; loadSource = "Windows counters"; }
                if (used == null && counters.DedicatedUsed != null)
                {
                    used = counters.DedicatedUsed;
                    total ??= target.TotalMemory > 0 ? target.TotalMemory : null;
                }
            }

            return new GpuReading(nv?.Name ?? target.Name, load, loadSource, used, total ?? (target.TotalMemory > 0 ? target.TotalMemory : null),
                nv?.TemperatureC, nv?.PowerWatts, processUsed, processBudget, DateTime.UtcNow);
        }

        /// <summary>This process's video memory on the card, from DXGI (what Whales itself uses, not the whole card).</summary>
        private (ulong? Used, ulong? Budget) ProcessMemory(long? luid)
        {
            if (luid is not long value) return (null, null);
            try
            {
                if (_adapter == null || _adapterLuid != value)
                {
                    _adapter?.Dispose();
                    _adapter = null;
                    _factory ??= DXGI.CreateDXGIFactory1<IDXGIFactory4>();
                    if (_factory.EnumAdapterByLuid((Vortice.Luid)value, out IDXGIAdapter3? adapter).Failure || adapter == null) return (null, null);
                    _adapter = adapter;
                    _adapterLuid = value;
                }
                var info = _adapter.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
                return ((ulong)info.CurrentUsage, (ulong)info.Budget);
            }
            catch
            {
                _adapter?.Dispose();
                _adapter = null;
                return (null, null);
            }
        }

        public void Dispose()
        {
            _nvml.Dispose();
            _pdh.Dispose();
            _adapter?.Dispose();
            _factory?.Dispose();
        }
    }

    /// <summary>
    /// NVML through nvml.dll (System32 with current drivers, NVSMI with old ones). Signatures from nvml.h; every call is
    /// checked and a missing function or an unsupported reading (NVML_ERROR_NOT_SUPPORTED) just leaves that value empty.
    /// </summary>
    internal sealed unsafe class NvmlReader : IDisposable
    {
        internal sealed record Values(string? Name, double? LoadPercent, ulong? MemoryUsed, ulong? MemoryTotal, double? TemperatureC, double? PowerWatts);

        [StructLayout(LayoutKind.Sequential)] private struct Utilization { public uint Gpu, Memory; }
        [StructLayout(LayoutKind.Sequential)] private struct Memory { public ulong Total, Free, Used; }

        private IntPtr _lib;
        private bool _tried, _initialized;
        private IntPtr _device;
        private GpuTarget? _deviceFor;

        private delegate* unmanaged<int> _shutdown;
        private delegate* unmanaged<uint*, int> _getCount;
        private delegate* unmanaged<uint, IntPtr*, int> _getByIndex;
        private delegate* unmanaged<byte*, IntPtr*, int> _getByUuid;
        private delegate* unmanaged<byte*, IntPtr*, int> _getByPci;
        private delegate* unmanaged<IntPtr, byte*, uint, int> _getName;
        private delegate* unmanaged<IntPtr, Utilization*, int> _getUtilization;
        private delegate* unmanaged<IntPtr, Memory*, int> _getMemory;
        private delegate* unmanaged<IntPtr, int, uint*, int> _getTemperature;
        private delegate* unmanaged<IntPtr, uint*, int> _getPower;
        private delegate* unmanaged<byte*, uint, int> _getDriverVersion;

        /// <summary>The NVIDIA driver version NVML reports (e.g. "566.36"), null without NVML.</summary>
        public string? DriverVersion()
        {
            if (!EnsureInitialized() || _getDriverVersion == null) return null;
            byte* text = stackalloc byte[96];
            new Span<byte>(text, 96).Clear();
            return _getDriverVersion(text, 95) == 0 ? CString(text, 96) : null;
        }

        public Values? Read(GpuTarget target)
        {
            if (!EnsureInitialized()) return null;
            if (_deviceFor != target)
            {
                _device = FindDevice(target);
                _deviceFor = target;
            }
            if (_device == IntPtr.Zero) return null;

            string? name = null;
            byte* text = stackalloc byte[96];
            new Span<byte>(text, 96).Clear();
            if (_getName != null && _getName(_device, text, 95) == 0) name = CString(text, 96);

            double? load = null;
            Utilization utilization;
            if (_getUtilization != null && _getUtilization(_device, &utilization) == 0) load = Math.Min(utilization.Gpu, 100u);

            ulong? used = null, total = null;
            Memory memory;
            if (_getMemory != null && _getMemory(_device, &memory) == 0 && memory.Total > 0) { used = memory.Used; total = memory.Total; }

            double? temperature = null;
            uint degrees;
            if (_getTemperature != null && _getTemperature(_device, 0 /* NVML_TEMPERATURE_GPU */, &degrees) == 0 && degrees is > 0 and < 150) temperature = degrees;

            double? power = null;
            uint milliwatts;
            if (_getPower != null && _getPower(_device, &milliwatts) == 0 && milliwatts > 0) power = milliwatts / 1000.0;

            return new Values(name, load, used, total, temperature, power);
        }

        private IntPtr FindDevice(GpuTarget target)
        {
            IntPtr device;
            if (target.CudaUuid != null && _getByUuid != null)
            {
                var uuid = Encoding.ASCII.GetBytes(target.CudaUuid + "\0");
                fixed (byte* p = uuid)
                    if (_getByUuid(p, &device) == 0) return device;
            }
            if (target.PciBusId != null && _getByPci != null)
            {
                var pci = Encoding.ASCII.GetBytes(target.PciBusId + "\0");
                fixed (byte* p = pci)
                    if (_getByPci(p, &device) == 0) return device;
            }

            // DirectML build: no CUDA ids, so match the name (only when exactly one card has it)
            if (_getCount == null || _getByIndex == null || _getName == null) return IntPtr.Zero;
            uint count = 0;
            if (_getCount(&count) != 0) return IntPtr.Zero;
            var matches = new List<IntPtr>();
            byte* text = stackalloc byte[96];
            for (uint i = 0; i < Math.Min(count, 64u); i++)
            {
                if (_getByIndex(i, &device) != 0) continue;
                new Span<byte>(text, 96).Clear();
                if (_getName(device, text, 95) == 0 && string.Equals(CString(text, 96), target.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                    matches.Add(device);
            }
            return matches.Count == 1 ? matches[0] : IntPtr.Zero;
        }

        private bool EnsureInitialized()
        {
            if (_tried) return _initialized;
            _tried = true;
            foreach (var path in new[]
            {
                Path.Combine(Environment.SystemDirectory, "nvml.dll"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll")
            })
            {
                if (File.Exists(path) && NativeLibrary.TryLoad(path, out _lib)) break;
            }
            if (_lib == IntPtr.Zero) return false;

            var init = (delegate* unmanaged<int>)Export("nvmlInit_v2");
            if (init == null || init() != 0) return false;
            _shutdown = (delegate* unmanaged<int>)Export("nvmlShutdown");
            _getCount = (delegate* unmanaged<uint*, int>)Export("nvmlDeviceGetCount_v2");
            _getByIndex = (delegate* unmanaged<uint, IntPtr*, int>)Export("nvmlDeviceGetHandleByIndex_v2");
            _getByUuid = (delegate* unmanaged<byte*, IntPtr*, int>)Export("nvmlDeviceGetHandleByUUID");
            _getByPci = (delegate* unmanaged<byte*, IntPtr*, int>)Export("nvmlDeviceGetHandleByPciBusId_v2");
            _getName = (delegate* unmanaged<IntPtr, byte*, uint, int>)Export("nvmlDeviceGetName");
            _getUtilization = (delegate* unmanaged<IntPtr, Utilization*, int>)Export("nvmlDeviceGetUtilizationRates");
            _getMemory = (delegate* unmanaged<IntPtr, Memory*, int>)Export("nvmlDeviceGetMemoryInfo");
            _getTemperature = (delegate* unmanaged<IntPtr, int, uint*, int>)Export("nvmlDeviceGetTemperature");
            _getPower = (delegate* unmanaged<IntPtr, uint*, int>)Export("nvmlDeviceGetPowerUsage");
            _getDriverVersion = (delegate* unmanaged<byte*, uint, int>)Export("nvmlSystemGetDriverVersion");
            _initialized = true;
            return true;
        }

        private IntPtr Export(string name) => NativeLibrary.TryGetExport(_lib, name, out var address) ? address : IntPtr.Zero;

        private static string CString(byte* text, int max)
        {
            int length = 0;
            while (length < max && text[length] != 0) length++;
            return Encoding.UTF8.GetString(text, length).Trim();
        }

        public void Dispose()
        {
            if (_initialized && _shutdown != null) _shutdown();
            _initialized = false;
            // nvml.dll stays loaded: another reader may start later, and unloading a driver library buys nothing
        }
    }

    /// <summary>
    /// Windows' GPU performance counters (any vendor): "GPU Engine(*)\Utilization Percentage" per process and engine,
    /// and "GPU Adapter Memory(*)\Dedicated Usage". Load is shown the way Task Manager does: per engine the sum over
    /// processes, then the busiest engine.
    /// </summary>
    internal sealed class PdhGpuCounters : IDisposable
    {
        private const int PdhMoreData = unchecked((int)0x800007D2);
        private const uint FmtDouble = 0x00000200, FmtLarge = 0x00000400, FmtNoCap100 = 0x00008000;
        private static readonly Regex EngineInstance = new(@"luid_0x([0-9a-f]{8})_0x([0-9a-f]{8})_phys_(\d+)_eng_(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private IntPtr _query, _engine, _memory;
        private bool _tried, _ok;

        public (double? LoadPercent, ulong? DedicatedUsed) Read(long luid)
        {
            if (!EnsureOpen()) return (null, null);
            if (PdhCollectQueryData(_query) != 0) return (null, null);
            string tag = GpuKey.LuidCounterTag(luid);

            double? load = null;
            var engines = new Dictionary<string, double>();
            foreach (var (name, value) in Items(_engine, FmtDouble | FmtNoCap100, large: false))
            {
                var m = EngineInstance.Match(name);
                if (!m.Success || !name.Contains(tag, StringComparison.OrdinalIgnoreCase)) continue;
                string engine = m.Groups[3].Value + ":" + m.Groups[4].Value;
                engines[engine] = engines.GetValueOrDefault(engine) + value;
            }
            if (engines.Count > 0) load = Math.Clamp(engines.Values.Max(), 0, 100);

            ulong? used = null;
            foreach (var (name, value) in Items(_memory, FmtLarge, large: true))
                if (name.Contains(tag, StringComparison.OrdinalIgnoreCase))
                    used = (used ?? 0) + (ulong)Math.Max(0, value);
            return (load, used);
        }

        private bool EnsureOpen()
        {
            if (_tried) return _ok;
            _tried = true;
            try
            {
                if (PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0) return false;
                if (PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _engine) != 0) return false;
                PdhAddEnglishCounterW(_query, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out _memory);
                PdhCollectQueryData(_query);   // rates need two samples; this is the first
                _ok = true;
            }
            catch { _ok = false; }
            return _ok;
        }

        // PDH_FMT_COUNTERVALUE_ITEM_W on x64: LPWSTR szName (8), DWORD CStatus (4), padding (4), 8-byte value union
        private const int ItemSize = 24;

        private static List<(string Name, double Value)> Items(IntPtr counter, uint format, bool large)
        {
            var items = new List<(string, double)>();
            if (counter == IntPtr.Zero) return items;
            uint size = 0;
            int status = PdhGetFormattedCounterArrayW(counter, format, ref size, out uint count, IntPtr.Zero);
            if (status != PdhMoreData || size == 0) return items;
            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArrayW(counter, format, ref size, out count, buffer) != 0) return items;
                for (int i = 0; i < count; i++)
                {
                    IntPtr item = buffer + i * ItemSize;
                    int cstatus = Marshal.ReadInt32(item, 8);
                    if (cstatus != 0 && cstatus != 1) continue;   // PDH_CSTATUS_VALID_DATA / NEW_DATA
                    string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item, 0)) ?? "";
                    long raw = Marshal.ReadInt64(item, 16);
                    items.Add((name, large ? raw : BitConverter.Int64BitsToDouble(raw)));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            return items;
        }

        public void Dispose()
        {
            if (_query != IntPtr.Zero) PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);
        [DllImport("pdh.dll")] private static extern int PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);
        [DllImport("pdh.dll")] private static extern int PdhCloseQuery(IntPtr query);
    }
}
