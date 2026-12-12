using Vortice.DXGI;

namespace Whales2.AILogic
{
    /// <summary>
    /// Picks the graphics card DirectML runs the model on. ONNX Runtime's DirectML device id is the adapter's
    /// index in DXGI's EnumAdapters1 order, and index 0 is often the integrated GPU on laptops with two. So this
    /// asks DXGI for the high-performance adapter and returns its index in that order, unless a card was chosen.
    /// </summary>
    internal static class DirectMLAdapter
    {
        internal readonly record struct Choice(int DeviceId, string Name, GpuAdapterInfo? Adapter = null);

        /// <summary>The hardware adapters (no software renderers), in EnumAdapters1 order.</summary>
        internal static List<GpuAdapterInfo> List()
        {
            var list = new List<GpuAdapterInfo>();
            try
            {
                using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
                for (uint i = 0; i < 16 && factory.EnumAdapters1(i, out IDXGIAdapter1 adapter).Success; i++)
                {
                    using (adapter)
                    {
                        var desc = adapter.Description1;
                        if ((desc.Flags & AdapterFlags.Software) != 0) continue;
                        list.Add(new GpuAdapterInfo((int)i, desc.Description.Trim(), (uint)desc.VendorId, (uint)desc.DeviceId,
                            (uint)desc.SubsystemId, (uint)desc.Revision, (ulong)desc.DedicatedVideoMemory,
                            GpuKey.LuidValue(desc.Luid.LowPart, desc.Luid.HighPart)));
                    }
                }
            }
            catch
            {
                // No DXGI: the caller falls back to the default adapter
            }
            return list;
        }

        internal static List<(string Id, string Name)> Items(IReadOnlyList<GpuAdapterInfo> adapters) =>
            adapters.Select(a => (a.HardwareId, a.Name)).ToList();

        internal static List<string> Keys(IReadOnlyList<GpuAdapterInfo> adapters) => GpuKey.MakeAll(Items(adapters));

        /// <summary>The chosen card (a <see cref="GpuKey"/>) if it's in the list right now, else Windows' high-performance card.</summary>
        internal static Choice Pick(string? preferredKey = null)
        {
            try
            {
                var hardware = List();
                if (hardware.Count == 0) return new Choice(0, "default adapter");

                if (GpuKey.Resolve(Items(hardware), preferredKey) is int chosen)
                    return ChoiceOf(hardware[chosen]);

                // Windows' own "high performance" pick (honours the per-app setting in Graphics settings)
                using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
                using var factory6 = factory.QueryInterfaceOrNull<IDXGIFactory6>();
                if (factory6 != null && factory6.EnumAdapterByGpuPreference(0, GpuPreference.HighPerformance, out IDXGIAdapter1? best).Success && best != null)
                {
                    using (best)
                    {
                        var luid = best.Description1.Luid;
                        long value = GpuKey.LuidValue(luid.LowPart, luid.HighPart);
                        foreach (var adapter in hardware)
                            if (adapter.Luid == value)
                                return ChoiceOf(adapter);
                    }
                }

                return ChoiceOf(hardware[0]);
            }
            catch
            {
                return new Choice(0, "default adapter");
            }
        }

        private static Choice ChoiceOf(GpuAdapterInfo adapter) => new(adapter.Index, adapter.Name, adapter);
    }
}
