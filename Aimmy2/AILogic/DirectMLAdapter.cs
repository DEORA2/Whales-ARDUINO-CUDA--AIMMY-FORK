using Vortice.DXGI;

namespace Whales2.AILogic
{
    /// <summary>
    /// Picks the graphics card DirectML runs the model on. ONNX Runtime's DirectML device id is the adapter's
    /// index in DXGI's EnumAdapters1 order, and index 0 is often the integrated GPU on laptops with two. So this
    /// asks DXGI for the high-performance adapter and returns its index in that order.
    /// </summary>
    internal static class DirectMLAdapter
    {
        internal readonly record struct Choice(int DeviceId, string Name);

        internal static Choice Pick()
        {
            try
            {
                using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();

                var hardware = new List<(int index, AdapterDescription1 desc)>();
                for (uint i = 0; i < 16 && factory.EnumAdapters1(i, out IDXGIAdapter1 adapter).Success; i++)
                {
                    using (adapter)
                    {
                        var desc = adapter.Description1;
                        if ((desc.Flags & AdapterFlags.Software) == 0) hardware.Add(((int)i, desc));
                    }
                }
                if (hardware.Count == 0) return new Choice(0, "default adapter");

                // Windows' own "high performance" pick (honours the per-app setting in Graphics settings)
                using var factory6 = factory.QueryInterfaceOrNull<IDXGIFactory6>();
                if (factory6 != null && factory6.EnumAdapterByGpuPreference(0, GpuPreference.HighPerformance, out IDXGIAdapter1? best).Success && best != null)
                {
                    using (best)
                    {
                        var luid = best.Description1.Luid;
                        foreach (var (index, desc) in hardware)
                            if (desc.Luid.LowPart == luid.LowPart && desc.Luid.HighPart == luid.HighPart)
                                return new Choice(index, desc.Description.Trim());
                    }
                }

                return new Choice(hardware[0].index, hardware[0].desc.Description.Trim());
            }
            catch
            {
                return new Choice(0, "default adapter");
            }
        }
    }
}
