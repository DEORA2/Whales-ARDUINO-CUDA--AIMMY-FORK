using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Whales2.AILogic
{
    /// <summary>
    /// Lists the CUDA devices through the driver API in nvcuda.dll (installed with the NVIDIA driver), not through the
    /// CUDA runtime, so no cudart64_13.dll gets loaded from a random folder before the matched CUDA set is preloaded.
    /// Ordinals follow the driver's own order (CUDA_DEVICE_ORDER / CUDA_VISIBLE_DEVICES), the same as ONNX Runtime's device_id.
    /// </summary>
    internal static unsafe class CudaDevices
    {
        // Signatures from cuda.h (CUresult is an int enum, CUdevice an int, CUDAAPI is __stdcall = the x64 convention).
        // cuDeviceTotalMem and cuDeviceGetUuid are macros for the _v2 exports in CUDA 12 and 13 headers.
        // CUdevice_attribute values: CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MAJOR = 75, _MINOR = 76.
        private const int AttributeComputeMajor = 75, AttributeComputeMinor = 76;
        private static readonly object Gate = new();
        private static IReadOnlyList<CudaDeviceInfo>? _cached;
        private static string? _cachedError;
        private static IntPtr _lib;

        /// <summary>Every CUDA device (empty with a reason when there's no NVIDIA driver or CUDA can't start). Cached after the first call.</summary>
        public static IReadOnlyList<CudaDeviceInfo> List(out string? error, bool refresh = false)
        {
            lock (Gate)
            {
                if (_cached == null || refresh)
                    _cached = Enumerate(out _cachedError);
                error = _cachedError;
                return _cached;
            }
        }

        public static IReadOnlyList<CudaDeviceInfo> List() => List(out _);

        /// <summary>The device a saved key points at, else device 0 (CUDA puts the fastest card first by default).</summary>
        public static (int Ordinal, CudaDeviceInfo? Device) Resolve(string? key)
        {
            var devices = List();
            int? found = GpuKey.Resolve(Items(devices), key);
            if (found is int i) return (devices[i].Ordinal, devices[i]);
            return (0, devices.FirstOrDefault(d => d.Ordinal == 0));
        }

        /// <summary>
        /// Whether ONNX Runtime 1.32's CUDA provider (CUDA 13 build) has code that runs on this compute capability. Its
        /// kernels are built for compute 7.5, 8.0, 8.6, 8.9 and 12.0, plus compute 12.0 PTX (read from the fatbins in
        /// onnxruntime_providers_cuda.dll). Compiled code runs on its own version and later minor versions of the same
        /// major, and PTX only on its version and newer, so 7.5, 8.x and 12.0+ are covered: the GTX 16, RTX 20, 30, 40 and
        /// 50 series. GTX 10 series, MX 150-350 and Titan V (below 7.5) and the compute 9-11 data-centre cards (H100,
        /// B200, Thor) have nothing that runs.
        /// </summary>
        public static bool RunsCudaBuild(ComputeCapability c) =>
            (c.Major == 7 && c.Minor >= 5) || c.Major == 8 || c.Major >= 12;

        /// <summary>The words every "card not supported" reason contains, so the fix for it can be recognised.</summary>
        public const string UnsupportedMarker = "isn't supported by the CUDA build";

        /// <summary>Why this card can't run the CUDA build, or null when it can or the driver didn't say.</summary>
        public static string? TooOldForCuda(CudaDeviceInfo? device)
        {
            if (device?.Compute is not { } c || RunsCudaBuild(c)) return null;
            return $"{device.Name} (CUDA compute {c}) {UnsupportedMarker}, which runs on GTX 16 and RTX 20 series and newer " +
                   "gaming cards. The DirectML build runs on it.";
        }

        /// <summary>The first card the CUDA build supports, for when the default one isn't (null when there's none).</summary>
        public static CudaDeviceInfo? FirstSupported() =>
            List().FirstOrDefault(d => d.Compute is { } c && RunsCudaBuild(c));

        public static List<(string Id, string Name)> Items(IReadOnlyList<CudaDeviceInfo> devices) =>
            devices.Select(d => (d.Uuid ?? d.PciBusId ?? $"cuda{d.Ordinal}", d.Name)).ToList();

        public static List<string> Keys(IReadOnlyList<CudaDeviceInfo> devices) => GpuKey.MakeAll(Items(devices));

        private static IReadOnlyList<CudaDeviceInfo> Enumerate(out string? error)
        {
            error = null;
            var list = new List<CudaDeviceInfo>();
            try
            {
                if (_lib == IntPtr.Zero)
                {
                    string path = Path.Combine(Environment.SystemDirectory, "nvcuda.dll");
                    if (!File.Exists(path)) { error = "No NVIDIA driver with CUDA (nvcuda.dll not found)."; return list; }
                    // Never freed: ONNX Runtime's CUDA provider uses the same driver library
                    if (!NativeLibrary.TryLoad(path, out _lib)) { error = "nvcuda.dll couldn't be loaded."; return list; }
                }

                var cuInit = (delegate* unmanaged[Stdcall]<uint, int>)Export("cuInit");
                var getCount = (delegate* unmanaged[Stdcall]<int*, int>)Export("cuDeviceGetCount");
                var get = (delegate* unmanaged[Stdcall]<int*, int, int>)Export("cuDeviceGet");
                var getName = (delegate* unmanaged[Stdcall]<byte*, int, int, int>)Export("cuDeviceGetName");
                if (cuInit == null || getCount == null || get == null || getName == null) { error = "nvcuda.dll is missing basic functions."; return list; }
                IntPtr uuidExport = Export("cuDeviceGetUuid_v2");
                if (uuidExport == IntPtr.Zero) uuidExport = Export("cuDeviceGetUuid");
                var getUuid = (delegate* unmanaged[Stdcall]<byte*, int, int>)uuidExport;
                var getPci = (delegate* unmanaged[Stdcall]<byte*, int, int, int>)Export("cuDeviceGetPCIBusId");
                var totalMem = (delegate* unmanaged[Stdcall]<nuint*, int, int>)Export("cuDeviceTotalMem_v2");
                var getLuid = (delegate* unmanaged[Stdcall]<byte*, uint*, int, int>)Export("cuDeviceGetLuid");
                var getAttribute = (delegate* unmanaged[Stdcall]<int*, int, int, int>)Export("cuDeviceGetAttribute");

                int status = cuInit(0);
                if (status != 0)
                {
                    error = status switch
                    {
                        100 => "CUDA doesn't see an NVIDIA GPU.",               // CUDA_ERROR_NO_DEVICE
                        35 => "The NVIDIA driver is too old for CUDA 13.",       // CUDA_ERROR_INSUFFICIENT_DRIVER
                        _ => $"CUDA couldn't start (error {status})."
                    };
                    return list;
                }

                int count = 0;
                if (getCount(&count) != 0 || count < 0) { error = "CUDA couldn't count the GPUs."; return list; }

                byte* name = stackalloc byte[256];
                byte* uuidBytes = stackalloc byte[16];
                byte* bus = stackalloc byte[64];
                byte* luidBytes = stackalloc byte[8];
                for (int ordinal = 0; ordinal < Math.Min(count, 64); ordinal++)
                {
                    int device;
                    if (get(&device, ordinal) != 0) continue;

                    new Span<byte>(name, 256).Clear();
                    string deviceName = getName(name, 255, device) == 0 ? CString(name, 256) : $"CUDA device {ordinal}";

                    string? uuid = null;
                    if (getUuid != null && getUuid(uuidBytes, device) == 0)
                        uuid = GpuKey.FormatUuid(new ReadOnlySpan<byte>(uuidBytes, 16));

                    string? pci = null;
                    new Span<byte>(bus, 64).Clear();
                    if (getPci != null && getPci(bus, 63, device) == 0)
                        pci = CString(bus, 64);

                    ulong memory = 0;
                    if (totalMem != null)
                    {
                        nuint bytes = 0;
                        if (totalMem(&bytes, device) == 0) memory = bytes;
                    }

                    long? luid = null;
                    uint nodeMask = 0;
                    if (getLuid != null && getLuid(luidBytes, &nodeMask, device) == 0)
                        luid = *(long*)luidBytes;   // LUID { DWORD LowPart; LONG HighPart; }

                    ComputeCapability? compute = null;
                    int major = 0, minor = 0;
                    if (getAttribute != null && getAttribute(&major, AttributeComputeMajor, device) == 0 &&
                        getAttribute(&minor, AttributeComputeMinor, device) == 0 && major > 0 && minor >= 0)
                        compute = new ComputeCapability(major, minor);

                    list.Add(new CudaDeviceInfo(ordinal, deviceName, uuid, pci, memory, luid, compute));
                }
                if (list.Count == 0) error = "CUDA doesn't see an NVIDIA GPU.";
            }
            catch (Exception ex)
            {
                error = $"CUDA devices couldn't be listed: {ex.Message}";
            }
            return list;
        }

        private static IntPtr Export(string name) =>
            NativeLibrary.TryGetExport(_lib, name, out var address) ? address : IntPtr.Zero;

        private static string CString(byte* text, int max)
        {
            int length = 0;
            while (length < max && text[length] != 0) length++;
            return Encoding.UTF8.GetString(text, length).Trim();
        }
    }
}
