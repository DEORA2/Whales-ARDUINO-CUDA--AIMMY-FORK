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
        /// <summary>NVIDIA driver too old for CUDA 12.</summary>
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
    internal sealed record CudaCheck(
        CudaState State,
        string? DriverVersion,
        IReadOnlyDictionary<string, string> Found,
        IReadOnlyList<string> Missing,
        IReadOnlyList<string> DirsToAdd,
        IReadOnlyList<string> Preload);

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
    /// Finds the NVIDIA CUDA 12 and cuDNN 9 DLLs that ONNX Runtime's CUDA provider loads, puts their folders on PATH,
    /// and when they're missing installs them headless: NVIDIA's redistributable zips (no installer, no admin) are
    /// downloaded, checked against NVIDIA's SHA-256, and only the needed DLLs are unpacked into a per-user folder.
    /// </summary>
    internal static class CudaSetup
    {
        // onnxruntime_providers_cuda.dll (ONNX Runtime 1.23) imports exactly these (dumpbin /dependents)...
        public static readonly string[] CudaDlls = { "cudart64_12.dll", "cublas64_12.dll", "cublasLt64_12.dll", "cufft64_11.dll" };
        // ...plus cudnn64_9.dll, which loads its sub-libraries by name at run time (all must resolve from PATH)
        public static readonly string[] CudnnDlls =
        {
            "cudnn64_9.dll", "cudnn_graph64_9.dll", "cudnn_ops64_9.dll", "cudnn_cnn64_9.dll", "cudnn_adv64_9.dll",
            "cudnn_heuristic64_9.dll", "cudnn_engines_precompiled64_9.dll", "cudnn_engines_runtime_compiled64_9.dll"
        };
        public static IEnumerable<string> RequiredDlls => CudaDlls.Concat(CudnnDlls);

        /// <summary>CUDA 12 minor-version compatibility needs driver 528.33 or newer on Windows.</summary>
        public const double MinDriver = 528.33;
        public const string CudaVersion = "12.9.2";
        public const string CudnnVersion = "9.21.1";

        private const string CudaRedist = "https://developer.download.nvidia.com/compute/cuda/redist/";
        private const string CudnnRedist = "https://developer.download.nvidia.com/compute/cudnn/redist/";

        // Pinned from https://developer.download.nvidia.com/compute/cuda/redist/redistrib_12.9.2.json and
        // .../cudnn/redist/redistrib_9.21.1.json (windows-x86_64, cuDNN's cuda12 build). cuDNN 9.22 and later
        // are ~1.9 GB for Windows, so 9.21.1 (677 MB, with RTX 50-series support) is used.
        public static readonly CudaPackage[] Packages =
        {
            new("cudart", "CUDA runtime",
                CudaRedist + "cuda_cudart/windows-x86_64/cuda_cudart-windows-x86_64-12.9.79-archive.zip",
                3521238, "179e9c43b0735ffe67207b3da556eb5a0c50f3047961882b7657d3b822d34ef8",
                650_000, new[] { "cudart64_12.dll" }),
            new("cufft", "cuFFT",
                CudaRedist + "libcufft/windows-x86_64/libcufft-windows-x86_64-11.4.1.4-archive.zip",
                198361265, "f26f80bb9abff3269c548e1559e8c2b4ba58ccb8acc6095bbc6404fc962d4b80",
                287_200_000, new[] { "cufft64_11.dll" }),
            new("cublas", "cuBLAS",
                CudaRedist + "libcublas/windows-x86_64/libcublas-windows-x86_64-12.9.2.10-archive.zip",
                549731131, "62782c354e1536118caab8fe5fd295ac5fd9076e4814aba0bdaf032fe2b833ae",
                771_300_000, new[] { "cublas64_12.dll", "cublasLt64_12.dll" }),
            new("cudnn", "cuDNN 9",
                CudnnRedist + "cudnn/windows-x86_64/cudnn-windows-x86_64-9.21.1.3_cuda12-archive.zip",
                676848984, "b08e44a464e8d534f334cf9b9aadaecb0614c81bcfeb8b0a30c1fd9890620120",
                1_054_000_000, Array.Empty<string>(), AllCudnnDlls: true),
        };

        /// <summary>Where Whales' own copy goes: %LOCALAPPDATA%\Whales\cuda12 (or WHALES_CUDA_DIR).</summary>
        public static string InstallRoot { get; } =
            Environment.GetEnvironmentVariable("WHALES_CUDA_DIR") is { Length: > 0 } custom
                ? Path.GetFullPath(custom)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Whales", "cuda12");

        public static string InstallBin => Path.Combine(InstallRoot, "bin");
        private static string DownloadDir => Path.Combine(InstallRoot, "downloads");

        #region Check

        // DLLs that must come from the same build, so from one folder: cuBLAS needs its own cuBLASLt, and cudnn64_9.dll
        // loads its sub-libraries by name (Windows would take each from the first folder that has it).
        private static readonly string[][] MatchedSets = { new[] { "cublasLt64_12.dll", "cublas64_12.dll" }, CudnnDlls };
        private static readonly string[] SingleDlls = { "cudart64_12.dll", "cufft64_11.dll" };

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
            // else the first complete set found anywhere. No complete set anywhere: the set is missing.
            foreach (var set in MatchedSets)
            {
                string? dir = null;
                if (own && HasAll(InstallBin, set)) dir = InstallBin;
                if (dir == null)
                {
                    var picks = set.Select(dll => loaderDirs.FirstOrDefault(d => File.Exists(Path.Combine(d, dll)))).ToList();
                    if (picks.All(d => d != null) && picks.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1) dir = picks[0];
                }
                dir ??= anywhere.FirstOrDefault(d => HasAll(d, set));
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

            var preload = missing.Count == 0 ? LoadOrder(RequiredDlls).Select(d => found[d]).ToList() : new List<string>();
            return new CudaCheck(state, driver, found, missing, dirsToAdd, preload);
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

        /// <summary>Libraries before the DLLs that import them (cuBLASLt before cuBLAS, cuDNN's graph library first, cudnn64_9 last).</summary>
        private static IEnumerable<string> LoadOrder(IEnumerable<string> dlls) =>
            dlls.OrderBy(d => d.Equals("cublasLt64_12.dll", StringComparison.OrdinalIgnoreCase) || d.Equals("cudnn_graph64_9.dll", StringComparison.OrdinalIgnoreCase) ? 0
                            : d.Equals("cublas64_12.dll", StringComparison.OrdinalIgnoreCase) || d.Equals("cudnn64_9.dll", StringComparison.OrdinalIgnoreCase) ? 2 : 1);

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
                    if (name.Equals("CUDA_PATH", StringComparison.OrdinalIgnoreCase) || name.StartsWith("CUDA_PATH_V12", StringComparison.OrdinalIgnoreCase))
                        dirs.Add(Path.Combine(e.Value?.ToString() ?? "", "bin"));
                }
            }
            catch { }

            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            dirs.AddRange(VersionDirs(Path.Combine(pf, "NVIDIA GPU Computing Toolkit", "CUDA"), "v12.").Select(d => Path.Combine(d, "bin")));
            // cuDNN 9's installer: NVIDIA\CUDNN\v9.x\bin\12.y (newer ones add \x64); also a plain bin
            foreach (var cudnn in VersionDirs(Path.Combine(pf, "NVIDIA", "CUDNN"), "v9."))
            {
                string bin = Path.Combine(cudnn, "bin");
                foreach (var cuda12 in VersionDirs(bin, "12."))
                {
                    dirs.Add(Path.Combine(cuda12, "x64"));
                    dirs.Add(cuda12);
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

        /// <summary>Puts the folders first on this process's PATH, so ONNX Runtime finds the DLLs without a restart.</summary>
        public static void AddToProcessPath(IEnumerable<string> dirs)
        {
            var current = LiteralPath(Environment.GetEnvironmentVariable("PATH")).ToList();
            var have = new HashSet<string>(current.Select(LiteralKey), StringComparer.OrdinalIgnoreCase);
            var add = dirs.Where(d => !have.Contains(LiteralKey(d))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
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

        /// <summary>Every DLL this package provides is already in <see cref="InstallBin"/> (sizes match the archive).</summary>
        private static bool Unpacked(CudaPackage p)
        {
            try
            {
                string manifest = Path.Combine(InstallRoot, "whales-cuda.json");
                if (!File.Exists(manifest)) return false;
                using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
                if (!doc.RootElement.TryGetProperty("files", out var files)) return false;
                bool any = false;
                foreach (var f in files.EnumerateObject())
                {
                    if (!p.Wants(f.Name)) continue;
                    any = true;
                    var fi = new FileInfo(Path.Combine(InstallBin, f.Name));
                    if (!fi.Exists || fi.Length != f.Value.GetInt64()) return false;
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
            var sizes = ReadManifestFiles();
            var buffer = new byte[1 << 20];
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                // entry.Name has no folders, so nothing can be written outside the bin folder
                string target = Path.Combine(InstallBin, entry.Name);
                var existing = new FileInfo(target);
                if (existing.Exists && existing.Length == entry.Length && sizes.TryGetValue(entry.Name, out long known) && known == entry.Length)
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
                WriteManifestFiles(sizes);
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

        private static Dictionary<string, long> ReadManifestFiles()
        {
            var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(ManifestPath)) return sizes;
                using var doc = JsonDocument.Parse(File.ReadAllText(ManifestPath));
                if (doc.RootElement.TryGetProperty("files", out var files))
                    foreach (var f in files.EnumerateObject()) sizes[f.Name] = f.Value.GetInt64();
            }
            catch { }
            return sizes;
        }

        private static void WriteManifestFiles(Dictionary<string, long> sizes, IEnumerable<CudaPackage>? packages = null)
        {
            var data = new Dictionary<string, object>
            {
                ["cuda"] = CudaVersion,
                ["cudnn"] = CudnnVersion,
                ["files"] = sizes.OrderBy(k => k.Key).ToDictionary(k => k.Key, k => k.Value)
            };
            if (packages != null) data["packages"] = packages.Select(p => p.FileName).ToArray();
            string temp = ManifestPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, ManifestPath, overwrite: true);
        }

        private static void WriteManifest(IEnumerable<CudaPackage> packages) => WriteManifestFiles(ReadManifestFiles(), packages);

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
                IntPtr loaded = GetModuleHandle(name);
                if (loaded != IntPtr.Zero)
                {
                    string? already = ModulePath(loaded);
                    if (already != null && !string.Equals(Path.GetFullPath(already), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                        problems.Add($"{name} is already loaded from {Path.GetDirectoryName(already)}");
                    continue;
                }
                // LOAD_WITH_ALTERED_SEARCH_PATH: what it imports comes from its own folder first
                if (LoadLibraryEx(path, IntPtr.Zero, 0x00000008) == IntPtr.Zero)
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

            var problems = Preload(LoadOrder(RequiredDlls).Select(d => check.Found[d]));
            if (problems.Count > 0)
            {
                needsRestart = problems.Any(p => p.Contains("already loaded"));
                return string.Join("; ", problems) + (needsRestart ? ". Restart Whales to use the new files." : ".");
            }

            try
            {
                IntPtr cudart = GetModuleHandle("cudart64_12.dll");
                if (cudart == IntPtr.Zero) return "The CUDA runtime didn't load.";
                var count = Marshal.GetDelegateForFunctionPointer<CudaIntOut>(NativeLibrary.GetExport(cudart, "cudaGetDeviceCount"));
                int status = count(out int devices);
                if (status == 35) return "Your NVIDIA driver is too old for CUDA 12. Update it, then restart Whales.";
                if (status == 100 || (status == 0 && devices < 1)) return "CUDA doesn't see an NVIDIA GPU.";
                if (status != 0) return $"CUDA couldn't start (error {status}).";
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
