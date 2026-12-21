namespace Whales2.AILogic
{
    /// <summary>Why the CUDA build runs the model on the CPU, which decides the fix Whales offers.</summary>
    internal enum CpuFallbackKind
    {
        /// <summary>The model isn't on the CPU (or this is the DirectML build).</summary>
        None,
        /// <summary>No NVIDIA card: only the DirectML build can use this PC's graphics card.</summary>
        NoNvidiaGpu,
        /// <summary>An NVIDIA card older than the CUDA build supports (CudaDevices.RunsCudaBuild): DirectML runs on it.</summary>
        GpuTooOld,
        /// <summary>The NVIDIA driver is missing or too old for CUDA 13.</summary>
        Driver,
        /// <summary>CUDA 13 / cuDNN 9 files aren't on this PC: Whales can set them up.</summary>
        CudaNotSetUp,
        /// <summary>Anything else: CUDA was set up but didn't start (the reason says why).</summary>
        CudaFailed,
    }
}
