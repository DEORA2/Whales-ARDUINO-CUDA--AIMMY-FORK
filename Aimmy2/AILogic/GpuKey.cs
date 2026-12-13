namespace Whales2.AILogic
{
    /// <summary>A hardware graphics adapter as DXGI lists it. <see cref="Index"/> is its EnumAdapters1 position (DirectML's device id).</summary>
    internal sealed record GpuAdapterInfo(int Index, string Name, uint VendorId, uint DeviceId, uint SubsystemId, uint Revision,
        ulong DedicatedMemory, long Luid)
    {
        /// <summary>PCI identity, the same after reboots and driver updates: vendor, device, subsystem and revision.</summary>
        public string HardwareId => $"{VendorId:X4}:{DeviceId:X4}:{SubsystemId:X8}:{Revision:X2}";
        public bool IsNvidia => VendorId == 0x10DE;
    }

    /// <summary>
    /// A CUDA device as the NVIDIA driver lists it. <see cref="Ordinal"/> is the device id ONNX Runtime takes.
    /// <see cref="Compute"/> is null when the driver didn't say.
    /// </summary>
    internal sealed record CudaDeviceInfo(int Ordinal, string Name, string? Uuid, string? PciBusId, ulong TotalMemory, long? Luid,
        ComputeCapability? Compute = null);

    /// <summary>A CUDA compute capability, e.g. 8.9 for an RTX 40 series card.</summary>
    internal readonly record struct ComputeCapability(int Major, int Minor)
    {
        public override string ToString() => $"{Major}.{Minor}";
    }

    /// <summary>The graphics card a model runs on, with every id the readouts can match it by (NVML, DXGI, counters).</summary>
    internal sealed record GpuTarget(string Name, long? Luid, string? CudaUuid, string? PciBusId, bool Nvidia, ulong TotalMemory)
    {
        public static GpuTarget From(CudaDeviceInfo d) => new(d.Name, d.Luid, d.Uuid, d.PciBusId, true, d.TotalMemory);
        public static GpuTarget From(GpuAdapterInfo a) => new(a.Name, a.Luid, null, null, a.IsNvidia, a.DedicatedMemory);
    }

    /// <summary>
    /// The saved choice of graphics card. Indexes and LUIDs change between reboots (and when an eGPU or a display moves),
    /// so the choice is saved as "id|name" (the PCI ids for DXGI, the GPU UUID for CUDA), with "#n" for the n-th of
    /// several identical cards, and found again in the current list at every load.
    /// </summary>
    internal static class GpuKey
    {
        public static string Make(string id, string name, int occurrence = 1) =>
            $"{id}|{name.Trim()}" + (occurrence > 1 ? $"#{occurrence}" : "");

        /// <summary>Keys for a list of (id, name), numbering identical cards in list order.</summary>
        public static List<string> MakeAll(IReadOnlyList<(string Id, string Name)> items)
        {
            var keys = new List<string>(items.Count);
            var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, name) in items)
            {
                string plain = Make(id, name);
                seen[plain] = seen.TryGetValue(plain, out int n) ? n + 1 : 1;
                keys.Add(Make(id, name, seen[plain]));
            }
            return keys;
        }

        public static bool TryParse(string? key, out string id, out string name, out int occurrence)
        {
            id = name = "";
            occurrence = 1;
            if (string.IsNullOrWhiteSpace(key)) return false;
            int bar = key.IndexOf('|');
            if (bar <= 0 || bar == key.Length - 1) return false;
            id = key[..bar];
            name = key[(bar + 1)..];
            int hash = name.LastIndexOf('#');
            if (hash > 0 && int.TryParse(name[(hash + 1)..], out int n) && n > 1)
            {
                occurrence = n;
                name = name[..hash];
            }
            return true;
        }

        /// <summary>The card's name stored in a key (for showing a saved choice that isn't in the list right now).</summary>
        public static string? NameOf(string? key) => TryParse(key, out _, out string name, out _) ? name : null;

        /// <summary>
        /// Position in <paramref name="items"/> of the saved card, or null when it isn't there (use automatic then).
        /// Matches id and name first (the n-th identical card, else the first), then the id alone, then the name alone.
        /// </summary>
        public static int? Resolve(IReadOnlyList<(string Id, string Name)> items, string? key)
        {
            if (!TryParse(key, out string id, out string name, out int occurrence)) return null;

            var exact = new List<int>();
            for (int i = 0; i < items.Count; i++)
                if (Same(items[i].Id, id) && Same(items[i].Name, name)) exact.Add(i);
            if (exact.Count > 0) return exact[Math.Min(occurrence, exact.Count) - 1];

            for (int i = 0; i < items.Count; i++)
                if (Same(items[i].Id, id)) return i;
            for (int i = 0; i < items.Count; i++)
                if (Same(items[i].Name, name)) return i;
            return null;
        }

        private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

        /// <summary>"GPU-xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx", the form nvidia-smi and NVML use for a 16-byte CUDA UUID.</summary>
        public static string FormatUuid(ReadOnlySpan<byte> b)
        {
            if (b.Length < 16) throw new ArgumentException("A GPU UUID is 16 bytes.", nameof(b));
            return $"GPU-{b[0]:x2}{b[1]:x2}{b[2]:x2}{b[3]:x2}-{b[4]:x2}{b[5]:x2}-{b[6]:x2}{b[7]:x2}-{b[8]:x2}{b[9]:x2}-" +
                   $"{b[10]:x2}{b[11]:x2}{b[12]:x2}{b[13]:x2}{b[14]:x2}{b[15]:x2}";
        }

        /// <summary>A Windows LUID (LowPart, HighPart) as one 64-bit value: HighPart in the top 32 bits.</summary>
        public static long LuidValue(uint lowPart, int highPart) => ((long)highPart << 32) | lowPart;

        /// <summary>The LUID part of a "GPU Engine" performance-counter instance name: "luid_0x00000000_0x0000D1A2".</summary>
        public static string LuidCounterTag(long luid) => $"luid_0x{(uint)(luid >> 32):X8}_0x{(uint)luid:X8}";

        public static string FormatMemory(ulong bytes) =>
            bytes >= 1UL << 30 ? $"{bytes / (double)(1UL << 30):0.#} GB" : $"{bytes / (double)(1UL << 20):0} MB";
    }
}
