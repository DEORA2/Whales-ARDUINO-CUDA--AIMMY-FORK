using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Whales2.AILogic
{
    /// <summary>
    /// Runs a model on CUDA with a CUDA graph: the GPU work for one inference is recorded once and then
    /// replayed every frame, which removes most of the per-run launch overhead (on an RTX 4080 Laptop a
    /// 640 YOLO model went from ~240 to ~400 runs/s).
    ///
    /// A CUDA graph needs fixed input/output addresses on the GPU, so the frame is written into a
    /// page-locked host buffer (<see cref="Input"/>), copied to a fixed GPU buffer, the graph is replayed,
    /// and the first output is copied back into <see cref="Output"/>. Only fixed input sizes work, which
    /// is fine here: changing the image size creates a new AIManager (and runner).
    /// </summary>
    internal sealed unsafe class CudaGraphRunner : IDisposable
    {
        // cudart64_13.dll is loaded by full path before the session (CudaSetup.PrepareForSession), so these bind to that copy.
        // The CUDA runtime works in the device's primary context, the one ONNX Runtime's buffers live in.
        [DllImport("cudart64_13.dll")] private static extern int cudaMemcpy(IntPtr dst, IntPtr src, nuint count, int kind);
        [DllImport("cudart64_13.dll")] private static extern int cudaMallocHost(out IntPtr ptr, nuint size);
        [DllImport("cudart64_13.dll")] private static extern int cudaFreeHost(IntPtr ptr);
        [DllImport("cudart64_13.dll")] private static extern int cudaSetDevice(int device);
        private const int HostToDevice = 1, DeviceToHost = 2;

        public InferenceSession Session { get; }
        /// <summary>False for a session bound to GPU buffers without a CUDA graph (TensorRT, see <see cref="ForSession"/>).</summary>
        public bool UsesCudaGraph { get; private init; } = true;
        /// <summary>The CUDA device the input and outputs live on.</summary>
        public int DeviceId => _deviceId;
        /// <summary>The model's input in GPU memory (fixed for this runner): the GPU capture writes here, then calls <see cref="RunPrepared"/>.</summary>
        public IntPtr InputDevicePointer => DevicePointer(_inputGpu);
        public string InputName { get; }
        public string OutputName { get; }
        /// <summary>Page-locked input buffer, NCHW float [1, 3, size, size]. Fill it, then call <see cref="Run"/>.</summary>
        public Span<float> Input => new((void*)_inputHost, _inputLength);
        /// <summary>First model output, refreshed by <see cref="Run"/>.</summary>
        public DenseTensor<float> Output { get; }

        private readonly OrtMemoryInfo _gpuInfo;
        private readonly OrtAllocator _gpuAllocator;
        private readonly OrtIoBinding _binding;
        private readonly RunOptions _runOptions = new();
        private readonly OrtValue _inputGpu;
        private readonly List<OrtValue> _outputsGpu = new();
        private IntPtr _inputHost;
        private readonly int _inputLength;
        private readonly float[] _outputHost;
        private GCHandle _outputHandle;
        private readonly int _deviceId;
        private bool _disposed;

        private CudaGraphRunner(InferenceSession session, int imageSize, Dictionary<string, long[]> outputShapes, int deviceId)
        {
            Session = session;
            InputName = session.InputNames[0];
            OutputName = session.OutputNames[0];
            _deviceId = deviceId;

            try
            {
                _gpuInfo = new OrtMemoryInfo("Cuda", OrtAllocatorType.DeviceAllocator, deviceId, OrtMemType.Default);
                _gpuAllocator = new OrtAllocator(session, _gpuInfo);

                long[] inputShape = { 1, 3, imageSize, imageSize };
                _inputLength = 3 * imageSize * imageSize;
                _inputGpu = OrtValue.CreateAllocatedTensorValue(_gpuAllocator, TensorElementType.Float, inputShape);
                SelectDevice();
                Check(cudaMallocHost(out _inputHost, (nuint)(_inputLength * sizeof(float))), "cudaMallocHost");
                Input.Clear();

                _binding = session.CreateIoBinding();
                _binding.BindInput(InputName, _inputGpu);
                foreach (var name in session.OutputNames)
                {
                    var value = OrtValue.CreateAllocatedTensorValue(_gpuAllocator, TensorElementType.Float, outputShapes[name]);
                    _outputsGpu.Add(value);
                    _binding.BindOutput(name, value);
                }

                var primary = outputShapes[OutputName];
                _outputHost = new float[primary.Aggregate(1L, (a, d) => a * d)];
                _outputHandle = GCHandle.Alloc(_outputHost, GCHandleType.Pinned);
                Output = new DenseTensor<float>(_outputHost, primary.Select(d => (int)d).ToArray());
            }
            catch
            {
                // Out of graphics memory part-way, for example: free what was made, keep the session (the caller owns it)
                ReleaseBuffers();
                throw;
            }
        }

        /// <summary>
        /// Creates a CUDA graph session for a model with a float input of [1, 3, size, size].
        /// Returns null (with a reason) if the model or setup can't use CUDA graphs; use a normal session then.
        /// </summary>
        public static CudaGraphRunner? TryCreate(string modelPath, int imageSize, IDictionary<string, string> cudaOptions,
            Func<SessionOptions> makeSessionOptions, out string? reason, int deviceId = 0)
        {
            reason = null;
            InferenceSession? session = null;
            CudaGraphRunner? runner = null;
            try
            {
                var outputShapes = GetOutputShapes(modelPath, imageSize, makeSessionOptions, out reason);
                if (outputShapes == null) return null;

                using var options = makeSessionOptions();
                options.IntraOpNumThreads = 2; // CUDA graph: the CPU only launches the graph
                options.InterOpNumThreads = 1;
                using (var cuda = new OrtCUDAProviderOptions())
                {
                    var settings = new Dictionary<string, string>(cudaOptions) { ["enable_cuda_graph"] = "1" };
                    cuda.UpdateOptions(settings);
                    options.AppendExecutionProvider_CUDA(cuda);
                }
                session = new InferenceSession(modelPath, options);
                if (session.InputMetadata[session.InputNames[0]].ElementDataType != TensorElementType.Float ||
                    session.OutputNames.Any(n => session.OutputMetadata[n].ElementDataType != TensorElementType.Float))
                {
                    reason = "model inputs/outputs are not float32";
                    session.Dispose();
                    return null;
                }

                runner = new CudaGraphRunner(session, imageSize, outputShapes, deviceId);
                // Warm-up runs; ONNX Runtime records the graph during these
                for (int i = 0; i < 3; i++) runner.Run();
                return runner;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                if (runner != null) runner.Dispose();
                else session?.Dispose();
                return null;
            }
        }

        /// <summary>Copies <see cref="Input"/> to the GPU, replays the graph and copies the first output back.</summary>
        public void Run()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            SelectDevice();
            Check(cudaMemcpy(DevicePointer(_inputGpu), _inputHost, (nuint)(_inputLength * sizeof(float)), HostToDevice), "copy to GPU");
            RunPrepared();
        }

        /// <summary>Runs on the input already in GPU memory (written to <see cref="InputDevicePointer"/>) and copies the first output back.</summary>
        public void RunPrepared()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            SelectDevice();
            Session.RunWithBinding(_runOptions, _binding);
            Check(cudaMemcpy(_outputHandle.AddrOfPinnedObject(), DevicePointer(_outputsGpu[0]),
                (nuint)(_outputHost.Length * sizeof(float)), DeviceToHost), "copy from GPU");
        }

        /// <summary>
        /// Binds an existing session (TensorRT, which builds its own engine) to fixed GPU buffers, without a CUDA graph, so
        /// its input can come straight from the GPU capture (and otherwise from page-locked memory). The runner owns the
        /// session from then on. Null (with a reason) when the model doesn't fit: the session stays usable as it was.
        /// </summary>
        public static CudaGraphRunner? ForSession(InferenceSession session, int imageSize, int deviceId, out string? reason)
        {
            reason = null;
            try
            {
                var input = session.InputMetadata[session.InputNames[0]];
                var dims = input.Dimensions;
                if (input.ElementDataType != TensorElementType.Float || dims.Length != 4 || (dims[2] > 0 && dims[2] != imageSize))
                {
                    reason = "the model's input isn't a float image of this size";
                    return null;
                }
                if (session.OutputNames.Any(n => session.OutputMetadata[n].ElementDataType != TensorElementType.Float))
                {
                    reason = "model outputs are not float32";
                    return null;
                }
                // Normal runs tell the output shapes for this size. Two different pictures must give the same shapes: a model
                // whose box count depends on the picture (NMS inside) can't have fixed output buffers
                Dictionary<string, long[]> ShapesFor(DenseTensor<float> picture)
                {
                    using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(session.InputNames[0], picture) });
                    return results.ToDictionary(r => r.Name, r => r.AsTensor<float>().Dimensions.ToArray().Select(d => (long)d).ToArray());
                }
                var zeros = new DenseTensor<float>(new[] { 1, 3, imageSize, imageSize });
                var noise = new DenseTensor<float>(new[] { 1, 3, imageSize, imageSize });
                uint seed = 2463534242;
                var span = noise.Buffer.Span;
                for (int i = 0; i < span.Length; i++) { seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5; span[i] = (seed & 0xFFFF) / 65535f; }
                var shapes = ShapesFor(zeros);
                var other = ShapesFor(noise);
                if (shapes.Any(kv => !other.TryGetValue(kv.Key, out var s) || !s.SequenceEqual(kv.Value)))
                {
                    reason = "the model's output size changes with the picture";
                    return null;
                }

                var runner = new CudaGraphRunner(session, imageSize, shapes, deviceId) { UsesCudaGraph = false };
                try { runner.Run(); }
                catch
                {
                    runner.DetachSession();
                    runner.Dispose();
                    throw;
                }
                return runner;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return null;
            }
        }

        private bool _sessionDetached;

        /// <summary>
        /// Dispose without disposing the session: a failed <see cref="ForSession"/>, or a bound session that stopped working
        /// with fixed buffers, which the caller then keeps running normally.
        /// </summary>
        public void DetachSession() => _sessionDetached = true;

        /// <summary>
        /// Output shapes for this input size. Fixed shapes come from the model; dynamic ones are found with
        /// one CPU run (CUDA graphs need every output buffer allocated up front).
        /// </summary>
        private static Dictionary<string, long[]>? GetOutputShapes(string modelPath, int imageSize,
            Func<SessionOptions> makeSessionOptions, out string? reason)
        {
            reason = null;
            using (var probeOptions = makeSessionOptions())
            using (var meta = new InferenceSession(modelPath, probeOptions))
            {
                var fixedShapes = meta.OutputNames.ToDictionary(n => n, n => meta.OutputMetadata[n].Dimensions.Select(d => (long)d).ToArray());
                var inputDims = meta.InputMetadata[meta.InputNames[0]].Dimensions;
                bool inputFits = inputDims.Length == 4 && (inputDims[2] <= 0 || inputDims[2] == imageSize);
                if (!inputFits)
                {
                    reason = $"model input {string.Join("x", inputDims)} does not match {imageSize}";
                    return null;
                }
                if (fixedShapes.Values.All(s => s.All(d => d > 0)))
                    return fixedShapes;

                // Dynamic output: run once on the CPU to see the real shapes for this size
                var input = new DenseTensor<float>(new[] { 1, 3, imageSize, imageSize });
                using var results = meta.Run(new[] { NamedOnnxValue.CreateFromTensor(meta.InputNames[0], input) });
                return results.ToDictionary(r => r.Name, r => r.AsTensor<float>().Dimensions.ToArray().Select(d => (long)d).ToArray());
            }
        }

        /// <summary>
        /// The CUDA runtime's current device is per thread, and the AI loop continues on thread-pool threads after
        /// each await: make the copies use this runner's GPU. Device 0 is CUDA's default, so it's left as it was.
        /// </summary>
        private void SelectDevice()
        {
            if (_deviceId != 0) Check(cudaSetDevice(_deviceId), "select GPU");
        }

        private static IntPtr DevicePointer(OrtValue value)
        {
            // The span points at GPU memory: only its address is used, it is never read or written
            var span = value.GetTensorMutableRawData();
            return (IntPtr)Unsafe.AsPointer(ref MemoryMarshal.GetReference(span));
        }

        private static void Check(int cudaError, string what)
        {
            if (cudaError != 0) throw new InvalidOperationException($"CUDA {what} failed (error {cudaError})");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseBuffers();
            if (!_sessionDetached) Session.Dispose();
        }

        /// <summary>Everything this runner made (not the session). Safe on a part-built runner.</summary>
        private void ReleaseBuffers()
        {
            _binding?.Dispose();
            _inputGpu?.Dispose();
            foreach (var v in _outputsGpu) v.Dispose();
            _outputsGpu.Clear();
            _gpuAllocator?.Dispose();
            _gpuInfo?.Dispose();
            _runOptions.Dispose();
            if (_inputHost != IntPtr.Zero)
            {
                cudaFreeHost(_inputHost);
                _inputHost = IntPtr.Zero;
            }
            if (_outputHandle.IsAllocated) _outputHandle.Free();
        }
    }
}
