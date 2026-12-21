using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Whales2.Other
{
    internal enum CudaState
    {
        /// <summary>Every DLL ONNX Runtime needs can be loaded now.</summary>
        Ready,
        /// <summary>Installed (e.g. the CUDA Toolkit, or Whales' own copy) but its folders aren't on PATH.</summary>
        NotOnPath,
        /// <summary>Some DLLs aren't on this PC: they can be downloaded.</summary>
        Missing,
        /// <summary>NVIDIA driver too old for CUDA 13.</summary>
        DriverTooOld,
        /// <summary>An NVIDIA GPU, but its driver (with CUDA) isn't installed.</summary>
        NoDriver,
        /// <summary>No NVIDIA GPU: CUDA can't be used, the CPU runs the model.</summary>
        NoNvidiaGpu
    }

    /// <summary>What the CUDA check found.</summary>
    /// <param name="Found">DLL name → full path where it was found (on PATH or not).</param>
    /// <param name="Missing">DLLs found nowhere.</param>
    /// <param name="DirsToAdd">Folders holding found DLLs that aren't on PATH yet.</param>
    /// <param name="Preload">Every chosen DLL, in load order (empty when some are missing). Loading these by full path
    /// before ONNX Runtime asks for them by name keeps matched sets together (cuBLAS + cuBLASLt, all of cuDNN) even
    /// when Windows would take them from different folders, e.g. a lone cudnn64_9.dll copied into System32.</param>
    /// <param name="WrongBuildCudnn">Folders with a complete cuDNN 9 that is another CUDA version's build (e.g. CUDA 12's),
    /// so it can't be used: said in the log and on the setup screen, so "missing" doesn't read as "not installed".</param>
    internal sealed record CudaCheck(
        CudaState State,
        string? DriverVersion,
        IReadOnlyDictionary<string, string> Found,
        IReadOnlyList<string> Missing,
        IReadOnlyList<string> DirsToAdd,
        IReadOnlyList<string> Preload,
        IReadOnlyList<string>? WrongBuildCudnn = null)
    {
        public IReadOnlyList<string> WrongBuildCudnnDirs => WrongBuildCudnn ?? Array.Empty<string>();
    }

    /// <summary>One NVIDIA redistributable archive (from NVIDIA's redistrib_*.json manifests).</summary>
    internal sealed record CudaPackage(
        string Key,
        string Label,
        string Url,
        long Size,
        string Sha256,
        long UnpackedSize,
        string[] Dlls,
        bool AllCudnnDlls = false)
    {
        public string FileName => Url[(Url.LastIndexOf('/') + 1)..];

        public bool Wants(string entryName) =>
            AllCudnnDlls
                ? entryName.StartsWith("cudnn", StringComparison.OrdinalIgnoreCase) && entryName.EndsWith("64_9.dll", StringComparison.OrdinalIgnoreCase)
                : Dlls.Contains(entryName, StringComparer.OrdinalIgnoreCase);
    }

    internal enum CudaSetupPhase { Waiting, Downloading, Resuming, Checking, Unpacking, Done, Failed, Skipped }

    /// <summary>Progress of one install step (a package, or adding to PATH).</summary>
    internal sealed record CudaSetupProgress(
        string Key,
        CudaSetupPhase Phase,
        string Detail,
        double Overall,          // 0..1 across the whole setup
        long BytesDone,          // downloaded bytes across all packages
        long BytesTotal,
        double BytesPerSecond);

    /// <summary>
    /// Finds the NVIDIA CUDA 13 and cuDNN 9 DLLs that ONNX Runtime's CUDA provider loads, puts their folders on PATH,
    /// and when they're missing installs them headless: NVIDIA's redistributable zips (no installer, no admin) are
    /// downloaded, checked against NVIDIA's SHA-256, and only the needed DLLs are unpacked into a per-user folder.
    /// </summary>
    internal static class CudaSetup
    {
        // onnxruntime_providers_cuda.dll (ONNX Runtime 1.32, CUDA 13 build) imports cuBLAS and cuBLASLt and loads cuDNN
        // when a layer needs it (Conv does). cudart64_13.dll is for Whales' own calls (CudaGraphRunner's copies, the GPU
        // test). cuFFT is only for FFT layers, which detection models don't have, so it isn't set up.
        public static readonly string[] CudaDlls = { "cudart64_13.dll", "cublas64_13.dll", "cublasLt64_13.dll" };
        // ...plus cudnn64_9.dll, which loads its sub-libraries by name at run time (all must resolve from PATH)
        public static readonly string[] CudnnDlls =
        {
            "cudnn64_9.dll", "cudnn_graph64_9.dll", "cudnn_ops64_9.dll", "cudnn_cnn64_9.dll", "cudnn_adv64_9.dll",
            "cudnn_heuristic64_9.dll", "cudnn_engines_precompiled64_9.dll", "cudnn_engines_runtime_compiled64_9.dll"
        };
        public static IEnumerable<string> RequiredDlls => CudaDlls.Concat(CudnnDlls);

        /// <summary>The CUDA major the DLLs must be built for (cuDNN's builds share file names, so it's checked inside them).</summary>
        public const int CudaMajor = 13;

        /// <summary>CUDA 13 runs on R580 drivers and newer (minor-version compatibility, NVIDIA's CUDA 13 release notes).</summary>
        public const double MinDriver = 580.00;
        public const string CudaVersion = "13.0.3";
        public const string CudnnVersion = "9.21.1";

        private const string CudaRedist = "https://developer.download.nvidia.com/compute/cuda/redist/";
        private const string CudnnRedist = "https://developer.download.nvidia.com/compute/cudnn/redist/";

        // Pinned from https://developer.download.nvidia.com/compute/cuda/redist/redistrib_13.0.3.json and
        // .../cudnn/redist/redistrib_9.21.1.json (windows-x86_64, cuDNN's cuda13 build). CUDA 13.0 is what ONNX Runtime
        // 1.32 is built with and what an R580 driver runs natively. Unpacked sizes are the archives' bin\x64 DLLs.
        public static readonly CudaPackage[] Packages =
        {
            new("cudart", "CUDA runtime",
                CudaRedist + "cuda_cudart/windows-x86_64/cuda_cudart-windows-x86_64-13.0.96-archive.zip",
                2873447, "a2ed875f9997aa24904fb70cc9db3acd9308433cde99bc8e63ec1271c9da31b4",
                480_000, new[] { "cudart64_13.dll" }),
            new("cublas", "cuBLAS",
                CudaRedist + "libcublas/windows-x86_64/libcublas-windows-x86_64-13.1.1.3-archive.zip",
                403660026, "d6dfb0f7ad09730bafa1fd948bc65472e28c8a6dc30b4a2b32191f2380f9282b",
                532_000_000, new[] { "cublas64_13.dll", "cublasLt64_13.dll" }),
            new("cudnn", "cuDNN 9",
                CudnnRedist + "cudnn/windows-x86_64/cudnn-windows-x86_64-9.21.1.3_cuda13-archive.zip",
                394593427, "a511373690548296fb75897a259f58a44f2419c89e848e5c46030ee0bd369bf4",
                552_000_000, Array.Empty<string>(), AllCudnnDlls: true),
        };

        /// <summary>
        /// Where Whales' own copy goes: %LOCALAPPDATA%\Whales\cuda13 (or WHALES_CUDA_DIR). The CUDA 12 copy earlier
        /// versions set up (%LOCALAPPDATA%\Whales\cuda12) isn't used: its cuDNN is the CUDA 12 build.
        /// </summary>
        public static string InstallRoot { get; } =
            Environment.GetEnvironmentVariable("WHALES_CUDA_DIR") is { Length: > 0 } custom
                ? Path.GetFullPath(custom)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Whales", "cuda13");

        public static string InstallBin => Path.Combine(InstallRoot, "bin");
        private static string DownloadDir => Path.Combine(InstallRoot, "downloads");

        #region Check

        // DLLs that must come from the same build, so from one folder: cuBLAS needs its own cuBLASLt, and cudnn64_9.dll
        // loads its sub-libraries by name (Windows would take each from the first folder that has it).
        private static readonly string[][] MatchedSets = { new[] { "cublasLt64_13.dll", "cublas64_13.dll" }, CudnnDlls };
        private static readonly string[] SingleDlls = { "cudart64_13.dll" };

        /// <summary>
        /// A folder's set can be used: cuDNN must be its CUDA 13 build (the CUDA 12 build has the same file names, e.g. in
        /// a CUDA 12 Toolkit's bin or Whales' old cuda12 copy, and ONNX Runtime can't use it). The other sets carry the
        /// CUDA major in their names. A cuDNN that names no CUDA build counts as usable; one that couldn't be read right now
        /// doesn't (the next check reads it again).
        /// </summary>
        private static bool BuiltForThisCuda(string[] set, string dir) =>
            set != CudnnDlls || (CudaBuildOfDll.TryCudnn(dir, out int? major) && (major == null || major == CudaMajor));

        /// <summary>A folder holding a complete cuDNN 9 of another CUDA version's build.</summary>
        private static bool OtherCudaBuild(string dir) =>
            CudnnDlls.All(dll => File.Exists(Path.Combine(dir, dll))) &&
            CudaBuildOfDll.TryCudnn(dir, out int? major) && major != null && major != CudaMajor;

        /// <summary>Quick check (file lookups only, no DLL is loaded): safe to run before the model loads.</summary>
        public static CudaCheck Check()
        {
            string? driver = DriverVersion(out double driverNumber, out bool nvidiaGpu);
            var loaderDirs = LoaderSearchDirs();   // where Windows looks right now
            var installed = CandidateDirs();       // where CUDA, cuDNN and Whales' own copy install themselves
            var anywhere = loaderDirs.Concat(installed).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            bool HasAll(string dir, IEnumerable<string> dlls) => dlls.All(dll => File.Exists(Path.Combine(dir, dll)));

            var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var missing = new List<string>();
            var dirsToAdd = new List<string>();

            void Use(string dll, string dir)
            {
                found[dll] = Path.Combine(dir, dll);
                if (!loaderDirs.Contains(dir, StringComparer.OrdinalIgnoreCase) && !dirsToAdd.Contains(dir, StringComparer.OrdinalIgnoreCase))
                    dirsToAdd.Add(dir);
            }

            // Whales' own copy wins whenever it's complete (it's known to work with this ONNX Runtime). Everything
            // chosen is loaded by full path right before a model loads, so Windows' search order can't swap in a
            // different copy, and the machine PATH coming before the user PATH doesn't matter.
            bool own = SafeDirExists(InstallBin);

            foreach (var dll in SingleDlls)
            {
                string? dir = own && File.Exists(Path.Combine(InstallBin, dll)) ? InstallBin
                    : anywhere.FirstOrDefault(d => File.Exists(Path.Combine(d, dll)));
                if (dir != null) Use(dll, dir);
                else missing.Add(dll);
            }

            // Matched sets come from one folder: Whales' copy, else the folder Windows would use for all of them,
            // else the first complete set found anywhere. No complete set (of the CUDA 13 build) anywhere: missing.
            foreach (var set in MatchedSets)
            {
                bool Usable(string d) => HasAll(d, set) && BuiltForThisCuda(set, d);
                string? dir = null;
                if (own && Usable(InstallBin)) dir = InstallBin;
                if (dir == null)
                {
                    var picks = set.Select(dll => loaderDirs.FirstOrDefault(d => File.Exists(Path.Combine(d, dll)))).ToList();
                    if (picks.All(d => d != null) && picks.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1 && BuiltForThisCuda(set, picks[0]!))
                        dir = picks[0];
                }
                dir ??= anywhere.FirstOrDefault(Usable);
                if (dir == null) missing.AddRange(set);
                else foreach (var dll in set) Use(dll, dir);
            }

            CudaState state;
            if (!nvidiaGpu) state = CudaState.NoNvidiaGpu;
            else if (driver == null) state = CudaState.NoDriver;
            else if (driverNumber < MinDriver) state = CudaState.DriverTooOld;
            else if (missing.Count > 0) state = CudaState.Missing;
            else if (dirsToAdd.Count > 0) state = CudaState.NotOnPath;
            else state = CudaState.Ready;

            var preload = missing.Count == 0 ? PreloadPaths(found) : new List<string>();
            // Only worth naming when cuDNN itself is what's missing
            var wrongBuild = missing.Contains("cudnn64_9.dll", StringComparer.OrdinalIgnoreCase)
                ? anywhere.Where(OtherCudaBuild).ToList()
                : new List<string>();
            return new CudaCheck(state, driver, found, missing, dirsToAdd, preload, wrongBuild);
        }

        /// <summary>
        /// Every chosen DLL by full path, in load order, plus cuDNN sub-libraries newer cuDNN 9 versions add (e.g.
        /// cudnn_engines_tensor_ir64_9.dll) from the chosen cuDNN folder, so cudnn64_9's by-name loads can't pick up a
        /// same-named file of another cuDNN build earlier on PATH.
        /// </summary>
        private static List<string> PreloadPaths(IReadOnlyDictionary<string, string> found)
        {
            var paths = RequiredDlls.Select(d => found[d]).ToList();
            string? cudnnDir = Path.GetDirectoryName(found["cudnn64_9.dll"]);
            if (cudnnDir != null)
            {
                try
                {
                    paths.AddRange(Directory.GetFiles(cudnnDir, "cudnn*64_9.dll")
                        .Where(p => !CudnnDlls.Contains(Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)));
                }
                catch { }
            }
            return LoadOrder(paths).ToList();
        }

        /// <summary>
        /// Right before ONNX Runtime creates a CUDA session: puts the folders on this process's PATH and loads the
        /// chosen DLLs by full path, so the provider's imports and cuDNN's own by-name loads reuse exactly these.
        /// Returns problems (empty when fine). Cheap when already done.
        /// </summary>
        public static List<string> PrepareForSession()
        {
            var check = Check();
            if (check.State is not (CudaState.Ready or CudaState.NotOnPath)) return new List<string>();
            AddToProcessPath(check.DirsToAdd);
            return Preload(check.Preload);
        }

        /// <summary>Libraries before the DLLs that import them (cuBLASLt before cuBLAS, cuDNN's graph library first, cudnn64_9 last). Names or full paths.</summary>
        private static IEnumerable<string> LoadOrder(IEnumerable<string> dlls) =>
            dlls.OrderBy(path =>
            {
                string d = Path.GetFileName(path);
                return d.Equals("cublasLt64_13.dll", StringComparison.OrdinalIgnoreCase) || d.Equals("cudnn_graph64_9.dll", StringComparison.OrdinalIgnoreCase) ? 0
                     : d.Equals("cublas64_13.dll", StringComparison.OrdinalIgnoreCase) || d.Equals("cudnn64_9.dll", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
            });

        /// <summary>The packages that hold the given missing DLLs.</summary>
        public static List<CudaPackage> PackagesFor(IEnumerable<string> missingDlls)
        {
            var list = missingDlls.ToList();
            return Packages.Where(p => list.Any(dll => p.Wants(dll))).ToList();
        }

        /// <summary>
        /// NVIDIA driver version from nvcuda.dll (installed with the driver): file version a.b.CD.EFGH is driver
        /// CDEFGH's last five digits, e.g. 32.0.16.2101 → 621.01. Null when there's no NVIDIA driver with CUDA.
        /// <paramref name="nvidiaGpu"/>: an NVIDIA display device (vendor 10DE) is present.
        /// </summary>
        public static string? DriverVersion(out double number, out bool nvidiaGpu)
        {
            number = 0;
            string nvcuda = Path.Combine(Environment.SystemDirectory, "nvcuda.dll");
            bool hasNvcuda = false;
            try { hasNvcuda = File.Exists(nvcuda); } catch { }
            nvidiaGpu = NvidiaDisplayPresent() ?? hasNvcuda;
            if (!hasNvcuda) return null;
            try
            {
                var v = FileVersionInfo.GetVersionInfo(nvcuda);
                int five = (v.FileBuildPart % 10) * 10000 + v.FilePrivatePart;
                if (five > 0)
                {
                    number = five / 100.0;
                    return $"{five / 100}.{five % 100:00}";
                }
            }
            catch { }
            number = MinDriver;   // unreadable version: don't block on it, the GPU test catches a real problem
            return "unknown";
        }

        /// <summary>A present display device with NVIDIA's PCI vendor ID (VEN_10DE); null if it can't be told.</summary>
        private static bool? NvidiaDisplayPresent()
        {
            var displayClass = new Guid("4d36e968-e325-11ce-bfc1-08002be10318");
            IntPtr set = SetupDiGetClassDevs(ref displayClass, IntPtr.Zero, IntPtr.Zero, 0x2 /* DIGCF_PRESENT */);
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return null;
            try
            {
                var info = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                var buffer = new byte[4096];
                for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref info); i++)
                {
                    if (!SetupDiGetDeviceRegistryProperty(set, ref info, 1 /* SPDRP_HARDWAREID */, out _, buffer, (uint)buffer.Length, out uint size)) continue;
                    string ids = System.Text.Encoding.Unicode.GetString(buffer, 0, (int)Math.Min(size, (uint)buffer.Length));
                    if (ids.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase)) return true;
                }
                return false;
            }
            catch { return null; }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr parent, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA info);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA info, uint property, out uint regType, byte[] buffer, uint size, out uint required);
        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        /// <summary>Where Windows looks for the DLLs when ONNX Runtime loads them: the app's folders, System32, then PATH.</summary>
        private static List<string> LoaderSearchDirs()
        {
            var dirs = new List<string>
            {
                AppContext.BaseDirectory,
                Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native"),
                Environment.SystemDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.Windows)
            };
            // Windows uses each PATH entry exactly as written: a quoted entry, a trailing space or an unexpanded
            // %VAR% doesn't work for it, so it doesn't count here either (CandidateDirs offers the fixed-up form)
            dirs.AddRange(LiteralPath(Environment.GetEnvironmentVariable("PATH")));
            return dirs.Where(SafeDirExists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Folders CUDA, cuDNN and Whales install into, newest version first.</summary>
        private static List<string> CandidateDirs()
        {
            var dirs = new List<string> { InstallBin };
            // PATH entries Windows can't use as written (quotes, spaces, %VARS%), in their working form
            foreach (var entry in LiteralPath(Environment.GetEnvironmentVariable("PATH")))
            {
                string fixedUp = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"').Trim());
                if (!string.Equals(fixedUp, entry, StringComparison.Ordinal)) dirs.Add(fixedUp);
            }
            try
            {
                foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
                {
                    string name = e.Key?.ToString() ?? "";
                    if (name.Equals("CUDA_PATH", StringComparison.OrdinalIgnoreCase) || name.StartsWith("CUDA_PATH_V13", StringComparison.OrdinalIgnoreCase))
                    {
                        // CUDA 13's redistributable archives keep the DLLs in bin\x64; look there and in bin
                        string root = e.Value?.ToString() ?? "";
                        dirs.Add(Path.Combine(root, "bin", "x64"));
                        dirs.Add(Path.Combine(root, "bin"));
                    }
                }
            }
            catch { }

            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            foreach (var toolkit in VersionDirs(Path.Combine(pf, "NVIDIA GPU Computing Toolkit", "CUDA"), "v13."))
            {
                dirs.Add(Path.Combine(toolkit, "bin", "x64"));
                dirs.Add(Path.Combine(toolkit, "bin"));
            }
            // cuDNN 9's installer: NVIDIA\CUDNN\v9.x\bin\13.y (newer ones add \x64); also a plain bin. Which CUDA a
            // cuDNN folder is for is checked inside its DLLs (BuiltForThisCuda), so a CUDA 12 one is never picked.
            foreach (var cudnn in VersionDirs(Path.Combine(pf, "NVIDIA", "CUDNN"), "v9."))
            {
                string bin = Path.Combine(cudnn, "bin");
                foreach (var cuda13 in VersionDirs(bin, "13."))
                {
                    dirs.Add(Path.Combine(cuda13, "x64"));
                    dirs.Add(cuda13);
                }
                dirs.Add(Path.Combine(bin, "x64"));
                dirs.Add(bin);
            }
            return dirs.Where(SafeDirExists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Subfolders named like "v12.6" / "12.9", newest first.</summary>
        private static IEnumerable<string> VersionDirs(string parent, string prefix)
        {
            try
            {
                if (!Directory.Exists(parent)) return Array.Empty<string>();
                return Directory.GetDirectories(parent)
                    .Select(d => (dir: d, name: Path.GetFileName(d)))
                    .Where(x => x.name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Select(x => (x.dir, ver: Version.TryParse(x.name.TrimStart('v', 'V'), out var v) ? v : new Version(0, 0)))
                    .OrderByDescending(x => x.ver)
                    .Select(x => x.dir)
                    .ToList();
            }
            catch { return Array.Empty<string>(); }
        }

        private static IEnumerable<string> LiteralPath(string? path) =>
            (path ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);

        /// <summary>A PATH entry as Windows compares it: literal, only a trailing slash ignored.</summary>
        private static string LiteralKey(string entry) => entry.TrimEnd('\\', '/');

        private static IEnumerable<string> SplitPath(string? path) =>
            (path ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => Environment.ExpandEnvironmentVariables(p.Trim().Trim('"')))
                .Where(p => p.Length > 0);

        private static bool SafeDirExists(string dir)
        {
            try { return dir.IndexOfAny(Path.GetInvalidPathChars()) < 0 && Directory.Exists(dir); }
            catch { return false; }
        }

        #endregion

        #region PATH

        /// <summary>
        /// Puts the folders first on this process's PATH, so ONNX Runtime finds the DLLs without a restart. Folders already
        /// on it stay where they are, unless <paramref name="moveToFront"/>: then they move ahead of the rest (for DLLs
        /// loaded later by bare name, e.g. TensorRT's builder resource, which must come from the chosen folder).
        /// </summary>
        public static void AddToProcessPath(IEnumerable<string> dirs, bool moveToFront = false)
        {
            var current = LiteralPath(Environment.GetEnvironmentVariable("PATH")).ToList();
            var wanted = dirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var keys = new HashSet<string>(wanted.Select(LiteralKey), StringComparer.OrdinalIgnoreCase);
            if (moveToFront)
            {
                var front = current.Take(wanted.Count).Select(LiteralKey).ToList();
                if (front.Count == wanted.Count && front.SequenceEqual(wanted.Select(LiteralKey), StringComparer.OrdinalIgnoreCase)) return;
                Environment.SetEnvironmentVariable("PATH", string.Join(";", wanted.Concat(current.Where(p => !keys.Contains(LiteralKey(p))))));
                return;
            }
            var have = new HashSet<string>(current.Select(LiteralKey), StringComparer.OrdinalIgnoreCase);
            var add = wanted.Where(d => !have.Contains(LiteralKey(d))).ToList();
            if (add.Count == 0) return;
            Environment.SetEnvironmentVariable("PATH", string.Join(";", add.Concat(current)));
        }

        /// <summary>
        /// Adds the folders to the user's PATH (HKCU\Environment, no admin needed), keeping its REG_EXPAND_SZ entries
        /// as they are, then tells running programs the environment changed. Returns the folders actually added.
        /// </summary>
        public static List<string> AddToUserPath(IEnumerable<string> dirs)
        {
            var added = new List<string>();
            using (var key = Registry.CurrentUser.CreateSubKey("Environment", writable: true))
            {
                string? name = key.GetValueNames().FirstOrDefault(n => n.Equals("Path", StringComparison.OrdinalIgnoreCase));
                var kind = name != null ? key.GetValueKind(name) : RegistryValueKind.ExpandString;
                string raw = name != null ? key.GetValue(name, "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "" : "";

                var entries = raw.Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
                bool expands = kind != RegistryValueKind.String;
                var have = new HashSet<string>(entries.Select(e => LiteralKey(expands ? Environment.ExpandEnvironmentVariables(e) : e)), StringComparer.OrdinalIgnoreCase);
                foreach (var dir in dirs)
                {
                    // Already on the machine PATH (only this process started without it): nothing to save
                    if (OnMachinePath(dir)) continue;
                    if (have.Add(LiteralKey(dir))) added.Add(dir);
                }
                if (added.Count == 0) return added;

                // Keep the user's PATH exactly as it is and only append to it
                string value = raw.Length == 0 ? string.Join(";", added) : raw.TrimEnd(';') + ";" + string.Join(";", added);
                key.SetValue(name ?? "Path", value,
                    kind == RegistryValueKind.String ? RegistryValueKind.String : RegistryValueKind.ExpandString);
            }
            BroadcastEnvironmentChange();
            return added;
        }

        private static bool OnMachinePath(string dir)
        {
            try
            {
                string want = LiteralKey(dir);
                return LiteralPath(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine))
                    .Any(p => LiteralKey(Environment.ExpandEnvironmentVariables(p)).Equals(want, StringComparison.OrdinalIgnoreCase));
            }
            catch { return false; }
        }

        /// <summary>The folders are on the user's or the machine's saved PATH (what new programs get).</summary>
        public static bool OnSavedPath(string dir)
        {
            string want = LiteralKey(dir);
            foreach (var target in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
            {
                try
                {
                    if (LiteralPath(Environment.GetEnvironmentVariable("PATH", target)).Any(p => LiteralKey(Environment.ExpandEnvironmentVariables(p)).Equals(want, StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
                catch { }
            }
            return false;
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);

        private static void BroadcastEnvironmentChange()
        {
            // Explorer re-reads the environment, so programs started from it see the new PATH. Never block on a hung window.
            Task.Run(() =>
            {
                try { SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, UIntPtr.Zero, "Environment", 0x0002, 3000, out _); } catch { }
            });
        }

        /// <summary>
        /// The user's saved PATH without <paramref name="dir"/>: every other entry stays exactly as written (empty ones and
        /// unexpanded %VARS% too). Null when the folder isn't on it, so nothing needs saving.
        /// </summary>
        internal static string? PathWithout(string raw, bool expands, string dir)
        {
            string want = LiteralKey(dir);
            var parts = raw.Split(';');
            var kept = parts.Where(e => e.Trim().Length == 0 ||
                !LiteralKey((expands ? Environment.ExpandEnvironmentVariables(e) : e).Trim().Trim('"')).Equals(want, StringComparison.OrdinalIgnoreCase)).ToList();
            return kept.Count == parts.Length ? null : string.Join(";", kept);
        }

        /// <summary>Takes the folder off the user's PATH (HKCU\Environment), keeping the rest as it is. True when it was there.</summary>
        public static bool RemoveFromUserPath(string dir)
        {
            using (var key = Registry.CurrentUser.CreateSubKey("Environment", writable: true))
            {
                string? name = key.GetValueNames().FirstOrDefault(n => n.Equals("Path", StringComparison.OrdinalIgnoreCase));
                if (name == null) return false;
                var kind = key.GetValueKind(name);
                string raw = key.GetValue(name, "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
                if (PathWithout(raw, kind != RegistryValueKind.String, dir) is not { } value) return false;
                key.SetValue(name, value, kind == RegistryValueKind.String ? RegistryValueKind.String : RegistryValueKind.ExpandString);
            }
            BroadcastEnvironmentChange();
            return true;
        }

        #endregion

        #region The CUDA 12 copy earlier versions set up

        /// <summary>Where Whales up to v2.10.0 put its own CUDA 12 copy. Settable so tests never touch the real folder.</summary>
        internal static string LegacyRoot { get; set; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Whales", "cuda12");

        /// <summary>
        /// The old CUDA 12 copy's size in bytes when it's there (its whales-cuda.json says CUDA 12.x), else null. This
        /// version can't use it (its cuDNN is the CUDA 12 build), so the setup offers to remove it.
        /// </summary>
        public static long? LegacyCopySize()
        {
            try
            {
                if (Path.GetFullPath(LegacyRoot).TrimEnd('\\').Equals(Path.GetFullPath(InstallRoot).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return null;
                string manifest = Path.Combine(LegacyRoot, "whales-cuda.json");
                if (!File.Exists(manifest)) return null;
                using (var doc = JsonDocument.Parse(File.ReadAllText(manifest)))
                {
                    if (!doc.RootElement.TryGetProperty("cuda", out var cuda) || cuda.GetString() is not { } version ||
                        !version.StartsWith("12.", StringComparison.Ordinal)) return null;
                }
                return new DirectoryInfo(LegacyRoot).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
            }
            catch { return null; }
        }

        /// <summary>
        /// Deletes the old CUDA 12 copy and takes its bin folder off the user's PATH once it's empty. Files in use (loaded
        /// into this or another program) stay. Returns the bytes that couldn't be deleted.
        /// </summary>
        public static long RemoveLegacyCopy()
        {
            if (LegacyCopySize() == null) return 0;
            long left = 0;
            // whales-cuda.json is what marks the folder as the old copy: it goes last, and only once everything else is
            // gone, so a removal stopped by files in use (an older Whales still running) can be offered again later
            string manifest = Path.GetFullPath(Path.Combine(LegacyRoot, "whales-cuda.json"));
            foreach (var file in Directory.EnumerateFiles(LegacyRoot, "*", SearchOption.AllDirectories)
                         .Where(f => !Path.GetFullPath(f).Equals(manifest, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                long length = 0;
                try
                {
                    length = new FileInfo(file).Length;
                    IntPtr loaded = GetModuleHandle(Path.GetFileName(file));
                    if (loaded != IntPtr.Zero && ModulePath(loaded) is { } path &&
                        string.Equals(Path.GetFullPath(path), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
                    {
                        left += length;
                        continue;
                    }
                    File.Delete(file);
                }
                catch { left += length; }
            }
            if (left == 0)
            {
                try { File.Delete(manifest); } catch { left += 1; }
            }
            foreach (var dir in Directory.EnumerateDirectories(LegacyRoot, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).Append(LegacyRoot))
            {
                try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch { }
            }
            string bin = Path.Combine(LegacyRoot, "bin");
            if (!Directory.Exists(bin))
            {
                try { RemoveFromUserPath(bin); } catch { }
            }
            return left;
        }

        #endregion

        #region Install

        private static readonly HttpClient Http = CreateHttp();

        private static HttpClient CreateHttp()
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(30),
                PooledConnectionLifetime = TimeSpan.FromMinutes(10)
            };
            var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Whales-CUDA-setup/1.0");
            return http;
        }

        /// <summary>Bytes needed on the install drive: the unpacked DLLs plus the biggest archive while it's unpacked.</summary>
        public static long SpaceNeeded(IReadOnlyCollection<CudaPackage> packages) =>
            packages.Count == 0 ? 0 : packages.Sum(p => p.UnpackedSize) + packages.Max(p => p.Size) + 200_000_000;

        /// <summary>Bytes still needed: packages not unpacked yet, minus what's already downloaded of them.</summary>
        public static long SpaceStillNeeded(IReadOnlyCollection<CudaPackage> packages)
        {
            var todo = packages.Where(p => !Unpacked(p)).ToList();
            if (todo.Count == 0) return 0;
            long Partial(CudaPackage p)
            {
                try
                {
                    var f = new FileInfo(Path.Combine(DownloadDir, p.FileName));
                    return f.Exists ? Math.Min(f.Length, p.Size) : 0;
                }
                catch { return 0; }
            }
            return todo.Sum(p => p.UnpackedSize) + todo.Max(p => p.Size - Partial(p)) + 200_000_000;
        }

        public static long FreeSpace()
        {
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(InstallRoot)) ?? "C:\\";
                return new DriveInfo(root).AvailableFreeSpace;
            }
            catch { return long.MaxValue; }
        }

        /// <summary>
        /// Downloads (resuming partial downloads), checks and unpacks each package into <see cref="InstallBin"/>,
        /// one at a time so only one archive is on disk at once. Throws on failure; partial downloads are kept so a
        /// retry continues where it stopped.
        /// </summary>
        public static async Task InstallAsync(IReadOnlyList<CudaPackage> packages, IProgress<CudaSetupProgress> progress, CancellationToken ct)
        {
            Directory.CreateDirectory(InstallBin);
            Directory.CreateDirectory(DownloadDir);

            long totalBytes = packages.Sum(p => p.Size);
            long totalUnpack = packages.Sum(p => p.UnpackedSize);
            long doneBefore = 0, unpackedBefore = 0;
            // Weights for the overall bar: downloading dominates, checking and unpacking are local and quick
            double Overall(long downloaded, long unpacked) =>
                Math.Clamp(0.86 * downloaded / Math.Max(1, totalBytes) + 0.14 * unpacked / Math.Max(1, totalUnpack), 0, 1);

            foreach (var p in packages)
            {
                ct.ThrowIfCancellationRequested();
                string zip = Path.Combine(DownloadDir, p.FileName);
                long downloadedBase = doneBefore, unpackedBase = unpackedBefore;

                // Already unpacked earlier (a retry after a later package failed): nothing to do
                if (Unpacked(p))
                {
                    doneBefore += p.Size;
                    unpackedBefore += p.UnpackedSize;
                    progress.Report(new(p.Key, CudaSetupPhase.Done, "Already set up", Overall(doneBefore, unpackedBefore), doneBefore, totalBytes, 0));
                    continue;
                }

                await DownloadAsync(p, zip, (phase, got, speed) =>
                {
                    long done = downloadedBase + got;
                    string detail = $"{Mb(got)} of {Mb(p.Size)}" + (speed > 0 ? $" · {Mb((long)speed)}/s" : "");
                    progress.Report(new(p.Key, phase, detail, Overall(done, unpackedBase), done, totalBytes, speed));
                }, ct);

                progress.Report(new(p.Key, CudaSetupPhase.Checking, "Checking NVIDIA's checksum", Overall(downloadedBase + p.Size, unpackedBase), downloadedBase + p.Size, totalBytes, 0));
                await VerifyAsync(p, zip, ct);

                await Task.Run(() => Unpack(p, zip, (got, total) =>
                {
                    long scaled = total > 0 ? (long)((double)got / total * p.UnpackedSize) : 0;
                    progress.Report(new(p.Key, CudaSetupPhase.Unpacking, $"Unpacking {Mb(got)} of {Mb(total)}",
                        Overall(downloadedBase + p.Size, unpackedBase + scaled), downloadedBase + p.Size, totalBytes, 0));
                }, ct), ct);

                try { File.Delete(zip); } catch { }
                doneBefore += p.Size;
                unpackedBefore += p.UnpackedSize;
                progress.Report(new(p.Key, CudaSetupPhase.Done, "Done", Overall(doneBefore, unpackedBefore), doneBefore, totalBytes, 0));
            }

            WriteManifest(packages);
            try { if (!Directory.EnumerateFileSystemEntries(DownloadDir).Any()) Directory.Delete(DownloadDir); } catch { }
        }

        /// <summary>
        /// Every DLL this package provides is already in <see cref="InstallBin"/>, unpacked from this very archive (sizes
        /// match). The archive is checked because an older version's files can have the same names and sizes (cuDNN's CUDA
        /// 12 and CUDA 13 builds do, for some files), e.g. in a WHALES_CUDA_DIR folder set up by an earlier Whales.
        /// </summary>
        private static bool Unpacked(CudaPackage p)
        {
            try
            {
                var (sizes, archives) = ReadManifest();
                bool any = false;
                foreach (var (name, size) in sizes)
                {
                    if (!p.Wants(name)) continue;
                    any = true;
                    if (!archives.TryGetValue(name, out var archive) || !archive.Equals(p.FileName, StringComparison.OrdinalIgnoreCase)) return false;
                    var fi = new FileInfo(Path.Combine(InstallBin, name));
                    if (!fi.Exists || fi.Length != size) return false;
                }
                return any && (p.AllCudnnDlls ? CudnnDlls : p.Dlls).All(d => File.Exists(Path.Combine(InstallBin, d)));
            }
            catch { return false; }
        }

        private static async Task DownloadAsync(CudaPackage p, string file, Action<CudaSetupPhase, long, double> report, CancellationToken ct)
        {
            const int attempts = 6;
            for (int attempt = 1; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                long have = File.Exists(file) ? new FileInfo(file).Length : 0;
                if (have > p.Size) { File.Delete(file); have = 0; }
                if (have == p.Size) { report(CudaSetupPhase.Downloading, have, 0); return; }

                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, p.Url);
                    if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
                    // The connect timeout doesn't cover waiting for the headers: a dropped link would hang here forever
                    HttpResponseMessage sent;
                    using (var headers = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        headers.CancelAfter(TimeSpan.FromSeconds(45));
                        try { sent = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("NVIDIA's server didn't answer."); }
                    }
                    using var response = sent;

                    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) { File.Delete(file); continue; }
                    response.EnsureSuccessStatusCode();
                    bool resumed = response.StatusCode == HttpStatusCode.PartialContent && have > 0;
                    if (!resumed) have = 0;   // the server sent the whole file: start over

                    report(resumed ? CudaSetupPhase.Resuming : CudaSetupPhase.Downloading, have, 0);
                    await using var body = await response.Content.ReadAsStreamAsync(ct);
                    await using var output = new FileStream(file, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);

                    var buffer = new byte[1 << 20];
                    var clock = Stopwatch.StartNew();
                    long windowStart = have; double windowTime = 0, speed = 0, lastReport = -1;
                    while (true)
                    {
                        // A stalled connection (no data for 30 s) is dropped and resumed
                        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        stall.CancelAfter(TimeSpan.FromSeconds(30));
                        int read;
                        try { read = await body.ReadAsync(buffer, stall.Token); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("The download stalled."); }
                        if (read == 0) break;
                        await output.WriteAsync(buffer.AsMemory(0, read), ct);
                        have += read;

                        double now = clock.Elapsed.TotalSeconds;
                        if (now - windowTime >= 1)
                        {
                            double rate = (have - windowStart) / (now - windowTime);
                            speed = speed == 0 ? rate : speed * 0.6 + rate * 0.4;
                            windowStart = have; windowTime = now;
                        }
                        if (now - lastReport >= 0.1) { report(CudaSetupPhase.Downloading, have, speed); lastReport = now; }
                    }
                    await output.FlushAsync(ct);
                    if (have != p.Size) throw new IOException($"The download ended early ({Mb(have)} of {Mb(p.Size)}).");
                    report(CudaSetupPhase.Downloading, have, speed);
                    return;
                }
                // Network errors, timeouts (an OperationCanceledException that isn't ours) and stalls: resume
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException
                                           && !ct.IsCancellationRequested && attempt < attempts)
                {
                    // Keep what's on disk and resume after a short wait
                    report(CudaSetupPhase.Resuming, File.Exists(file) ? new FileInfo(file).Length : 0, 0);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(2 * attempt, 10)), ct);
                }
            }
        }

        private static async Task VerifyAsync(CudaPackage p, string file, CancellationToken ct)
        {
            string hash;
            await using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
                hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
            if (!hash.Equals(p.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(file); } catch { }
                throw new InvalidDataException($"{p.Label} didn't match NVIDIA's checksum, so it was deleted. Try again.");
            }
        }

        /// <summary>Unpacks only the package's DLLs (and its licence) next to each other in the bin folder.</summary>
        private static void Unpack(CudaPackage p, string zip, Action<long, long> report, CancellationToken ct)
        {
            using var archive = ZipFile.OpenRead(zip);
            var entries = archive.Entries
                .Where(e => e.FullName.Contains("/bin/", StringComparison.OrdinalIgnoreCase) && p.Wants(e.Name))
                .ToList();
            if (entries.Count == 0) throw new InvalidDataException($"{p.Label}: no DLLs found in the archive.");

            long total = entries.Sum(e => e.Length), done = 0;
            var (sizes, archives) = ReadManifest();
            var buffer = new byte[1 << 20];
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                // entry.Name has no folders, so nothing can be written outside the bin folder
                string target = Path.Combine(InstallBin, entry.Name);
                var existing = new FileInfo(target);
                // Kept only when this archive wrote it (a retry after a later package failed)
                if (existing.Exists && existing.Length == entry.Length && sizes.TryGetValue(entry.Name, out long known) && known == entry.Length &&
                    archives.TryGetValue(entry.Name, out var from) && from.Equals(p.FileName, StringComparison.OrdinalIgnoreCase))
                {
                    done += entry.Length;
                    report(done, total);
                    continue;
                }

                string temp = target + ".partial";
                using (var input = entry.Open())
                using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                {
                    int read;
                    long lastReport = 0;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, read);
                        done += read;
                        if (done - lastReport > 8_000_000) { report(done, total); lastReport = done; }
                    }
                }
                if (new FileInfo(temp).Length != entry.Length)
                    throw new InvalidDataException($"{entry.Name} didn't unpack completely.");
                try { File.Move(temp, target, overwrite: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && File.Exists(target))
                {
                    try { File.Delete(temp); } catch { }
                    throw new IOException($"{entry.Name} is in use. Close other programs using CUDA (or restart Whales) and try again.");
                }
                sizes[entry.Name] = entry.Length;
                archives[entry.Name] = p.FileName;
                WriteManifestFiles(sizes, archives);
                report(done, total);
            }

            // NVIDIA's licence for these files
            var license = archive.Entries.FirstOrDefault(e => e.Name.Equals("LICENSE", StringComparison.OrdinalIgnoreCase) && e.FullName.Count(c => c == '/') == 1);
            if (license != null)
            {
                string dir = Path.Combine(InstallRoot, "licenses");
                Directory.CreateDirectory(dir);
                license.ExtractToFile(Path.Combine(dir, $"{p.Key}-LICENSE.txt"), overwrite: true);
            }
        }

        private static string ManifestPath => Path.Combine(InstallRoot, "whales-cuda.json");

        /// <summary>whales-cuda.json: each unpacked DLL's size, and the archive it came from (missing in older manifests).</summary>
        private static (Dictionary<string, long> Sizes, Dictionary<string, string> Archives) ReadManifest()
        {
            var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var archives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(ManifestPath)) return (sizes, archives);
                using var doc = JsonDocument.Parse(File.ReadAllText(ManifestPath));
                if (doc.RootElement.TryGetProperty("files", out var files))
                    foreach (var f in files.EnumerateObject()) sizes[f.Name] = f.Value.GetInt64();
                if (doc.RootElement.TryGetProperty("archives", out var from))
                    foreach (var f in from.EnumerateObject()) if (f.Value.GetString() is { } archive) archives[f.Name] = archive;
            }
            catch { }
            return (sizes, archives);
        }

        private static void WriteManifestFiles(Dictionary<string, long> sizes, Dictionary<string, string> archives, IEnumerable<CudaPackage>? packages = null)
        {
            var data = new Dictionary<string, object>
            {
                ["cuda"] = CudaVersion,
                ["cudnn"] = CudnnVersion,
                ["files"] = sizes.OrderBy(k => k.Key).ToDictionary(k => k.Key, k => k.Value),
                ["archives"] = archives.OrderBy(k => k.Key).ToDictionary(k => k.Key, k => k.Value)
            };
            if (packages != null) data["packages"] = packages.Select(p => p.FileName).ToArray();
            string temp = ManifestPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, ManifestPath, overwrite: true);
        }

        private static void WriteManifest(IEnumerable<CudaPackage> packages)
        {
            var (sizes, archives) = ReadManifest();
            WriteManifestFiles(sizes, archives, packages);
        }

        #endregion

        #region Loading and GPU test

        private delegate int CudaIntOut(out int value);

        /// <summary>
        /// Loads DLLs by full path so later loads by name (ONNX Runtime, cudnn64_9) reuse them. Returns the DLLs that
        /// were already loaded from a different file, or failed to load: those need a restart to change.
        /// </summary>
        public static List<string> Preload(IEnumerable<string> paths)
        {
            var problems = new List<string>();
            foreach (var path in paths)
            {
                string name = Path.GetFileName(path);
                // A cuDNN sub-library beyond the required set (PreloadPaths) is loaded so another copy can't be picked up,
                // but cuDNN may never load it itself: only a different copy already loaded is a problem then
                bool optional = name.StartsWith("cudnn", StringComparison.OrdinalIgnoreCase) &&
                                !CudnnDlls.Contains(name, StringComparer.OrdinalIgnoreCase);
                IntPtr loaded = GetModuleHandle(name);
                if (loaded != IntPtr.Zero)
                {
                    string? already = ModulePath(loaded);
                    if (already != null && !string.Equals(Path.GetFullPath(already), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                        problems.Add($"{name} is already loaded from {Path.GetDirectoryName(already)}");
                    continue;
                }
                // LOAD_WITH_ALTERED_SEARCH_PATH: what it imports comes from its own folder first
                if (LoadLibraryEx(path, IntPtr.Zero, 0x00000008) == IntPtr.Zero && !optional)
                    problems.Add($"{name} couldn't be loaded (error {Marshal.GetLastWin32Error()})");
            }
            return problems;
        }

        /// <summary>
        /// Loads every required DLL from where the check found it (the way ONNX Runtime will get them) and asks the
        /// CUDA runtime for the GPU count. Null when it all works. <paramref name="needsRestart"/> when another copy of
        /// a DLL was already loaded into Whales earlier, so only a restart picks up the new one.
        /// </summary>
        public static string? TestGpu(CudaCheck check, out bool needsRestart)
        {
            needsRestart = false;
            var missing = RequiredDlls.Where(d => !check.Found.ContainsKey(d)).ToList();
            if (missing.Count > 0) return $"Not found: {string.Join(", ", missing)}";

            var problems = Preload(PreloadPaths(check.Found));
            if (problems.Count > 0)
            {
                needsRestart = problems.Any(p => p.Contains("already loaded"));
                return string.Join("; ", problems) + (needsRestart ? ". Restart Whales to use the new files." : ".");
            }

            try
            {
                IntPtr cudart = GetModuleHandle("cudart64_13.dll");
                if (cudart == IntPtr.Zero) return "The CUDA runtime didn't load.";
                var count = Marshal.GetDelegateForFunctionPointer<CudaIntOut>(NativeLibrary.GetExport(cudart, "cudaGetDeviceCount"));
                int status = count(out int devices);
                if (status == 35) return "Your NVIDIA driver is too old for CUDA 13. Update it, then restart Whales.";
                if (status == 100 || (status == 0 && devices < 1)) return "CUDA doesn't see an NVIDIA GPU.";
                if (status != 0) return $"CUDA couldn't start (error {status}).";
                // CUDA starts on any NVIDIA card, but ONNX Runtime's CUDA code only runs on some (CudaDevices.RunsCudaBuild)
                var (_, device) = Whales2.AILogic.CudaDevices.Resolve(EngineSettings.GpuKey);
                if (Whales2.AILogic.CudaDevices.TooOldForCuda(device) is { } tooOld) return tooOld;
                return null;
            }
            catch (Exception ex)
            {
                return $"CUDA couldn't start: {ex.Message}";
            }
        }

        private static string? ModulePath(IntPtr module)
        {
            var buffer = new System.Text.StringBuilder(1024);
            return GetModuleFileName(module, buffer, buffer.Capacity) > 0 ? buffer.ToString() : null;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string moduleName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetModuleFileName(IntPtr module, System.Text.StringBuilder fileName, int size);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibraryEx(string fileName, IntPtr reserved, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr module);

        #endregion

        public static string Mb(long bytes) =>
            bytes >= 1_000_000_000 ? $"{bytes / 1e9:0.00} GB" : $"{Math.Max(0, bytes) / 1e6:0} MB";
    }
}
