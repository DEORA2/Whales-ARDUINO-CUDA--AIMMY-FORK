#if !WHALES_DIRECTML
using System.Runtime.InteropServices;
using System.Text;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Whales2.AILogic
{
    /// <summary>
    /// Turns the captured screen into the model's input without it leaving the graphics card: a compute shader crops,
    /// resizes and converts the scan square (BGRA bytes) into planar RGB floats in a D3D11 buffer, and CUDA copies that
    /// buffer straight into the model's input through Direct3D 11 interop. It replaces the CPU path (copy to system
    /// memory, MathUtil.BgraToPlanarRgbScaled, upload) and gives the same numbers: the shader does the same integer area
    /// average, fixed-point bilinear blend and byte-to-float table, and the same third-person mask.
    ///
    /// Only for a capture device on the same graphics card as the CUDA device (the card driving the display). Every
    /// call is made on the AI loop thread; the owner keeps the D3D11 device alive while it's used.
    /// </summary>
    internal sealed unsafe class GpuFrameConverter : IDisposable
    {
        #region CUDA runtime (D3D11 interop)

        // cudart64_13.dll is loaded by full path before any CUDA session (CudaSetup.PrepareForSession)
        private const string Cudart = "cudart64_13.dll";
        [DllImport(Cudart)] private static extern int cudaD3D11GetDevice(out int device, IntPtr adapter);
        [DllImport(Cudart)] private static extern int cudaGraphicsD3D11RegisterResource(out IntPtr resource, IntPtr d3dResource, uint flags);
        [DllImport(Cudart)] private static extern int cudaGraphicsResourceSetMapFlags(IntPtr resource, uint flags);
        [DllImport(Cudart)] private static extern int cudaGraphicsUnregisterResource(IntPtr resource);
        [DllImport(Cudart)] private static extern int cudaGraphicsMapResources(int count, ref IntPtr resources, IntPtr stream);
        [DllImport(Cudart)] private static extern int cudaGraphicsUnmapResources(int count, ref IntPtr resources, IntPtr stream);
        [DllImport(Cudart)] private static extern int cudaGraphicsResourceGetMappedPointer(out IntPtr devicePointer, out nuint size, IntPtr resource);
        [DllImport(Cudart)] private static extern int cudaMemcpyAsync(IntPtr dst, IntPtr src, nuint count, int kind, IntPtr stream);
        [DllImport(Cudart)] private static extern int cudaStreamSynchronize(IntPtr stream);
        [DllImport(Cudart)] private static extern int cudaSetDevice(int device);
        private const uint MapFlagsReadOnly = 1;     // cudaGraphicsMapFlagsReadOnly
        private const int DeviceToDevice = 3;        // cudaMemcpyDeviceToDevice

        private static void Check(int error, string what)
        {
            if (error != 0) throw new InvalidOperationException($"CUDA {what} failed (error {error})");
        }

        #endregion

        #region Shader

        // One thread per output pixel. Src is the scan square (BGRA, read as bytes again with round(x * 255)); Map holds
        // the resample map (start, end, weight per output row/column, as MathUtil.ResampleMap); Table is the byte-to-float
        // table (same size) or the area-average scale for each source row and column count (shrinking).
        private const string ShaderSource = @"
Texture2D<float4> Src : register(t0);
StructuredBuffer<int> Map : register(t1);
StructuredBuffer<float> Table : register(t2);
RWStructuredBuffer<float> Dst : register(u0);
cbuffer Params : register(b0)
{
    int SrcSize; int DstSize; int Mode; int Mask;
    int4 Valid;
    int MaxN; float ToFloat; int Pad0; int Pad1;
};

uint3 Px(int x, int y)
{
    if (x < Valid.x || y < Valid.y || x >= Valid.z || y >= Valid.w) return uint3(0, 0, 0);
    float4 c = Src.Load(int3(x, y, 0));
    return (uint3)round(saturate(c.rgb) * 255.0);
}

[numthreads(16, 16, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    int x = (int)id.x, y = (int)id.y;
    if (x >= DstSize || y >= DstSize) return;
    int plane = DstSize * DstSize;
    int idx = y * DstSize + x;
    float r = 0, g = 0, b = 0;
    if (Mask != 0 && y >= DstSize - DstSize / 2 && x < DstSize / 2)
    {
    }
    else if (Mode == 0)
    {
        uint3 p = Px(x, y);
        r = Table[p.r]; g = Table[p.g]; b = Table[p.b];
    }
    else if (Mode == 1)
    {
        int sy0 = Map[y], sy1 = Map[DstSize + y];
        int sx0 = Map[x], sx1 = Map[DstSize + x];
        uint3 sum = uint3(0, 0, 0);
        for (int sy = sy0; sy < sy1; sy++)
            for (int sx = sx0; sx < sx1; sx++)
                sum += Px(sx, sy);
        float s = Table[(sy1 - sy0) * MaxN + (sx1 - sx0)];
        r = (float)sum.r * s; g = (float)sum.g * s; b = (float)sum.b * s;
    }
    else
    {
        int y0 = Map[y], y1 = Map[DstSize + y], wy = Map[2 * DstSize + y], vy = 128 - wy;
        int x0 = Map[x], x1 = Map[DstSize + x], wx = Map[2 * DstSize + x], vx = 128 - wx;
        int3 a0 = (int3)Px(x0, y0), a1 = (int3)Px(x1, y0), c0 = (int3)Px(x0, y1), c1 = (int3)Px(x1, y1);
        int3 v = (a0 * vx + a1 * wx) * vy + (c0 * vx + c1 * wx) * wy;
        r = (float)v.r * ToFloat; g = (float)v.g * ToFloat; b = (float)v.b * ToFloat;
    }
    Dst[idx] = r;
    Dst[plane + idx] = g;
    Dst[2 * plane + idx] = b;
}";

        [DllImport("d3dcompiler_47.dll")]
        private static extern int D3DCompile(byte* source, nuint sourceSize, byte* sourceName, IntPtr defines, IntPtr include,
            byte* entryPoint, byte* target, uint flags1, uint flags2, out IntPtr code, out IntPtr errors);

        private static byte[]? _bytecode;
        private static readonly object CompileGate = new();

        /// <summary>The compiled shader (once per run; d3dcompiler_47.dll ships with Windows).</summary>
        private static byte[] Bytecode()
        {
            lock (CompileGate)
            {
                if (_bytecode != null) return _bytecode;
                byte[] source = Encoding.ASCII.GetBytes(ShaderSource);
                byte[] name = Encoding.ASCII.GetBytes("WhalesGpuCapture\0"), entry = Encoding.ASCII.GetBytes("main\0"), target = Encoding.ASCII.GetBytes("cs_5_0\0");
                IntPtr code, errors;
                int hr;
                fixed (byte* s = source) fixed (byte* n = name) fixed (byte* e = entry) fixed (byte* t = target)
                    hr = D3DCompile(s, (nuint)source.Length, n, IntPtr.Zero, IntPtr.Zero, e, t, 1u << 15 /* OPTIMIZATION_LEVEL3 */, 0, out code, out errors);
                string? message = null;
                if (errors != IntPtr.Zero)
                {
                    using var blob = new Vortice.Direct3D.Blob(errors);
                    message = Marshal.PtrToStringAnsi(blob.BufferPointer, (int)(nuint)blob.BufferSize);
                }
                if (hr < 0 || code == IntPtr.Zero)
                    throw new InvalidOperationException($"The GPU capture shader didn't compile (0x{hr:X8}): {message}");
                using (var blob = new Vortice.Direct3D.Blob(code))
                {
                    var bytes = new byte[(int)(nuint)blob.BufferSize];
                    Marshal.Copy(blob.BufferPointer, bytes, 0, bytes.Length);
                    _bytecode = bytes;
                }
                return _bytecode;
            }
        }

        #endregion

        private readonly ID3D11Device _device;
        private readonly ID3D11DeviceContext _context;
        private readonly ID3D11ComputeShader _shader;
        private readonly ID3D11Buffer _params;
        private readonly int _cudaDevice;

        // The scan square (copied from the desktop), the resample map and table, and the output with its CUDA registration
        private ID3D11Texture2D? _source;
        private ID3D11ShaderResourceView? _sourceView;
        private int _sourceSize;
        private ID3D11Buffer? _map, _table;
        private ID3D11ShaderResourceView? _mapView, _tableView;
        private int _mapSrc, _mapDst, _maxN;
        private ID3D11Buffer? _output;
        private ID3D11UnorderedAccessView? _outputView;
        private IntPtr _cudaOutput;
        private int _outputSize;
        private bool _disposed;

        // Reused binding arrays (no allocation per frame)
        private readonly ID3D11ShaderResourceView[] _views = new ID3D11ShaderResourceView[3];
        private readonly ID3D11UnorderedAccessView[] _uavs = new ID3D11UnorderedAccessView[1];
        private readonly ID3D11Buffer[] _constants = new ID3D11Buffer[1];
        private static readonly ID3D11ShaderResourceView[] NoViews = new ID3D11ShaderResourceView[3];
        private static readonly ID3D11UnorderedAccessView[] NoUavs = new ID3D11UnorderedAccessView[1];
        private static readonly uint[] KeepCounts = { unchecked((uint)-1) };
        private static readonly ID3D11Buffer[] NoConstants = new ID3D11Buffer[1];

        private GpuFrameConverter(ID3D11Device device, int cudaDevice)
        {
            _cudaDevice = cudaDevice;
            byte[] bytecode = Bytecode();
            // Its own wrapper and reference: the capture disposes its own when the display changes, while this object may
            // still be finishing a frame or waiting to be disposed by the AI loop
            _device = device.QueryInterface<ID3D11Device>();
            try
            {
                _context = _device.ImmediateContext;   // cached on this wrapper, released with it
                fixed (byte* code = bytecode)
                    _shader = _device.CreateComputeShader(code, (nuint)bytecode.Length, null);
                _params = _device.CreateBuffer(new BufferDescription(48, BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));
            }
            catch
            {
                _shader?.Dispose();
                _device.Dispose();
                throw;
            }
        }

        /// <summary>
        /// A converter for this capture device, or null (with a reason) when CUDA can't read its buffers: the device is on
        /// another graphics card than <paramref name="cudaDevice"/> (e.g. a laptop whose display runs on the integrated GPU).
        /// </summary>
        public static GpuFrameConverter? TryCreate(ID3D11Device device, int cudaDevice, out string? reason)
        {
            reason = null;
            try
            {
                SelectDevice(cudaDevice);
                using (var dxgi = device.QueryInterface<IDXGIDevice>())
                {
                    dxgi.GetAdapter(out IDXGIAdapter adapter).CheckError();
                    using (adapter)
                    {
                        int error = cudaD3D11GetDevice(out int captureDevice, adapter.NativePointer);
                        if (error != 0)
                        {
                            reason = $"the display's graphics card isn't a CUDA device (error {error})";
                            return null;
                        }
                        if (captureDevice != cudaDevice)
                        {
                            reason = $"the display runs on CUDA device {captureDevice}, the model on device {cudaDevice}";
                            return null;
                        }
                    }
                }
                return new GpuFrameConverter(device, cudaDevice);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                reason = "the CUDA runtime isn't loaded";
                return null;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return null;
            }
        }

        /// <summary>
        /// Crops <paramref name="visible"/> (desktop pixels) into a <paramref name="scanSize"/> square at
        /// (<paramref name="offsetX"/>, <paramref name="offsetY"/>), where the rest is black, converts it to
        /// <paramref name="modelSize"/> planar RGB floats and copies them to <paramref name="destination"/> (CUDA device
        /// memory, 3 x modelSize x modelSize floats). Returns once the copy has finished on the GPU, so the desktop frame
        /// can be released and the model can read the input. Throws when a step fails.
        /// </summary>
        public void Convert(ID3D11Texture2D desktop, Vortice.Mathematics.Box visible, int offsetX, int offsetY, int scanSize, int modelSize,
            bool mask, IntPtr destination)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureSource(scanSize);
            EnsureTables(scanSize, modelSize);
            EnsureOutput(modelSize);

            _context.CopySubresourceRegion(_source!, 0, (uint)offsetX, (uint)offsetY, 0, desktop, 0, visible);

            var map = _context.Map(_params, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
            try
            {
                int* p = (int*)map.DataPointer;
                p[0] = scanSize;
                p[1] = modelSize;
                p[2] = scanSize == modelSize ? 0 : scanSize > modelSize ? 1 : 2;
                p[3] = mask ? 1 : 0;
                p[4] = offsetX;
                p[5] = offsetY;
                p[6] = offsetX + (visible.Right - visible.Left);
                p[7] = offsetY + (visible.Bottom - visible.Top);
                p[8] = _maxN;
                ((float*)p)[9] = 1f / (255f * 128f * 128f);   // MathUtil's bilinear scale
                p[10] = 0;
                p[11] = 0;
            }
            finally
            {
                _context.Unmap(_params, 0);
            }

            _views[0] = _sourceView!; _views[1] = _mapView!; _views[2] = _tableView!;
            _uavs[0] = _outputView!;
            _constants[0] = _params;
            _context.CSSetShader(_shader, null, 0);
            _context.CSSetShaderResources(0, 3, _views);
            _context.CSSetUnorderedAccessViews(0, 1, _uavs, KeepCounts);
            _context.CSSetConstantBuffers(0, 1, _constants);
            uint groups = (uint)((modelSize + 15) / 16);
            _context.Dispatch(groups, groups, 1);
            // Unbind, so the output isn't still bound for writing while CUDA reads it
            _context.CSSetUnorderedAccessViews(0, 1, NoUavs, KeepCounts);
            _context.CSSetShaderResources(0, 3, NoViews);
            _context.Flush();   // hand the copy and the shader to the GPU now, not when CUDA asks for the buffer
            Array.Clear(_views);
            _uavs[0] = null!;
            _constants[0] = null!;

            // Mapping waits for the D3D11 work above; the copy runs after it on the same stream, and the synchronize makes
            // sure it's done before the desktop frame is released and before ONNX Runtime (on its own stream) reads it
            SelectDevice(_cudaDevice);
            IntPtr resource = _cudaOutput;
            Check(cudaGraphicsMapResources(1, ref resource, IntPtr.Zero), "map of the capture buffer");
            try
            {
                Check(cudaGraphicsResourceGetMappedPointer(out IntPtr source, out nuint size, resource), "capture buffer address");
                nuint bytes = (nuint)(3L * modelSize * modelSize * sizeof(float));
                if (size < bytes) throw new InvalidOperationException("The capture buffer is smaller than the model input.");
                Check(cudaMemcpyAsync(destination, source, bytes, DeviceToDevice, IntPtr.Zero), "copy to the model input");
            }
            finally
            {
                cudaGraphicsUnmapResources(1, ref resource, IntPtr.Zero);
            }
            Check(cudaStreamSynchronize(IntPtr.Zero), "capture copy");
        }

        private void EnsureSource(int size)
        {
            if (_source != null && _sourceSize == size) return;
            _sourceView?.Dispose();
            _source?.Dispose();
            _source = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)size,
                Height = (uint)size,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource
            });
            _sourceView = _device.CreateShaderResourceView(_source);
            _sourceSize = size;
        }

        /// <summary>The resample map and the float table for this pair of sizes (the same numbers MathUtil uses).</summary>
        private void EnsureTables(int scan, int model)
        {
            if (_map != null && _mapSrc == scan && _mapDst == model) return;
            _mapView?.Dispose(); _map?.Dispose(); _tableView?.Dispose(); _table?.Dispose();

            var ints = new int[3 * model];
            float[] table;
            _maxN = 0;
            if (scan == model)
            {
                table = global::AILogic.MathUtil.ByteToFloatTable();
            }
            else
            {
                var resample = global::AILogic.MathUtil.ResampleMap.For(scan, model);
                for (int i = 0; i < model; i++)
                {
                    ints[i] = resample.Start[i];
                    ints[model + i] = resample.End[i];
                    ints[2 * model + i] = resample.Weight[i];
                    if (resample.Shrinks) _maxN = Math.Max(_maxN, resample.End[i] - resample.Start[i]);
                }
                _maxN += 1;
                // Shrinking: MathUtil scales a sum over r rows and c columns by (1 / (255 r)) / c, in float
                table = new float[Math.Max(1, _maxN * _maxN)];
                for (int r = 1; r < _maxN; r++)
                {
                    float rowScale = 1f / (255f * r);
                    for (int c = 1; c < _maxN; c++) table[r * _maxN + c] = rowScale / c;
                }
            }

            (_map, _mapView) = StructuredBuffer(ints);
            (_table, _tableView) = StructuredBuffer(table);
            _mapSrc = scan;
            _mapDst = model;
        }

        /// <summary>An immutable structured buffer of 4-byte elements holding <paramref name="data"/>, with a view for the shader.</summary>
        private (ID3D11Buffer, ID3D11ShaderResourceView) StructuredBuffer<T>(T[] data) where T : unmanaged
        {
            if (sizeof(T) != 4) throw new ArgumentException("4-byte elements only", nameof(data));
            ID3D11Buffer buffer;
            fixed (T* p = data)
                buffer = _device.CreateBuffer(new BufferDescription((uint)(data.Length * 4), BindFlags.ShaderResource, ResourceUsage.Immutable,
                    CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 4), new SubresourceData((IntPtr)p));
            var view = _device.CreateShaderResourceView(buffer, new ShaderResourceViewDescription(buffer, Format.Unknown, 0, (uint)data.Length));
            return (buffer, view);
        }

        private void EnsureOutput(int model)
        {
            if (_output != null && _outputSize == model) return;
            ReleaseOutput();
            uint count = (uint)(3 * model * model);
            _output = _device.CreateBuffer(new BufferDescription(count * sizeof(float), BindFlags.UnorderedAccess, ResourceUsage.Default,
                CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, sizeof(float)));
            _outputView = _device.CreateUnorderedAccessView(_output, new UnorderedAccessViewDescription(_output, Format.Unknown, 0, count));
            SelectDevice(_cudaDevice);
            Check(cudaGraphicsD3D11RegisterResource(out _cudaOutput, _output.NativePointer, 0), "registration of the capture buffer");
            cudaGraphicsResourceSetMapFlags(_cudaOutput, MapFlagsReadOnly);
            _outputSize = model;
        }

        private void ReleaseOutput()
        {
            if (_cudaOutput != IntPtr.Zero)
            {
                try { SelectDevice(_cudaDevice); cudaGraphicsUnregisterResource(_cudaOutput); } catch { }
                _cudaOutput = IntPtr.Zero;
            }
            _outputView?.Dispose();
            _output?.Dispose();
            _outputView = null;
            _output = null;
            _outputSize = 0;
        }

        /// <summary>CUDA's current device is per thread, and the AI loop moves between threads: use the model's card.</summary>
        private static void SelectDevice(int device)
        {
            if (device != 0) Check(cudaSetDevice(device), "select GPU");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseOutput();   // CUDA lets go of the buffer before D3D11 frees it
            _mapView?.Dispose(); _map?.Dispose(); _tableView?.Dispose(); _table?.Dispose();
            _sourceView?.Dispose(); _source?.Dispose();
            try
            {
                // Nothing of this object stays bound on the device the CPU path may go on using
                _context.CSSetShader(null, null, 0);
                _context.CSSetConstantBuffers(0, 1, NoConstants);
            }
            catch { }
            _params.Dispose();
            _shader.Dispose();
            _device.Dispose();   // releases this wrapper's reference and its cached immediate context
        }
    }
}
#endif
