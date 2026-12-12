using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Whales2.Other
{
    /// <summary>Where usable TensorRT DLLs are (Whales' own copy or a folder on PATH), or why there are none.</summary>
    internal sealed record TensorRtCheck(bool Ready, string? Folder, Version? Version, bool OwnCopy, string? Problem)
    {
        public string VersionText => Version?.ToString(3) ?? "unknown";
    }

    /// <summary>The TensorRT DLLs found in a folder the user picked: where they are, their version and what to copy.</summary>
    internal sealed record TensorRtSource(string DllFolder, Version Version, IReadOnlyList<string> Files, long TotalBytes);

    /// <summary>
    /// TensorRT for the CUDA build. Whales doesn't download it: NVIDIA only offers the Windows zip behind a licence
    /// acceptance and publishes no checksum for it. The user downloads TensorRT 10 for CUDA 12, unzips it and picks the
    /// folder; the DLLs ONNX Runtime's TensorRT provider needs are checked and copied to %LOCALAPPDATA%\Whales\tensorrt\bin,
    /// then loaded by full path right before a TensorRT session, like the CUDA DLLs.
    /// </summary>
    internal static class TensorRtSetup
    {
        // onnxruntime_providers_tensorrt.dll (ONNX Runtime 1.23) imports nvinfer_10 and nvonnxparser_10 and loads
        // nvinfer_plugin_10 at run time; nvinfer loads its builder resource DLL by name when it builds an engine.
        public static readonly string[] RequiredDlls = { "nvinfer_10.dll", "nvonnxparser_10.dll", "nvinfer_plugin_10.dll" };
        public const string BuilderResourcePattern = "nvinfer_builder_resource*_10.dll";
        public const string DownloadPage = "https://developer.nvidia.com/tensorrt";
        public const int RequiredMajor = 10;

        /// <summary>%LOCALAPPDATA%\Whales. Settable so tests never touch the real folder.</summary>
        internal static string WhalesRoot { get; set; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Whales");
        public static string InstallRoot => Path.Combine(WhalesRoot, "tensorrt");
        public static string InstallBin => Path.Combine(InstallRoot, "bin");
        /// <summary>Built engines and timing caches (one folder per model, see SessionFactory.EngineCacheFolderName).</summary>
        public static string CacheRoot => Path.Combine(WhalesRoot, "trt-cache");

        #region Check

        /// <summary>Whales' own copy first, then any folder on PATH (or next to the app) with a complete, matching set.</summary>
        public static TensorRtCheck Check()
        {
            string? firstProblem = null;
            foreach (var (dir, own) in SearchDirs())
            {
                if (!RequiredDlls.All(d => File.Exists(Path.Combine(dir, d)))) continue;
                var versions = RequiredDlls.ToDictionary(d => d, d => ReadVersion(Path.Combine(dir, d)), StringComparer.OrdinalIgnoreCase);
                string? problem = VersionProblem(versions, out var version);
                if (problem == null) return new TensorRtCheck(true, dir, version, own, null);
                firstProblem ??= $"{dir}: {problem}";
            }
            return new TensorRtCheck(false, null, null, false, firstProblem ?? "TensorRT isn't set up.");
        }

        private static IEnumerable<(string Dir, bool Own)> SearchDirs()
        {
            if (SafeDirExists(InstallBin)) yield return (InstallBin, true);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { InstallBin.TrimEnd('\\') };
            var others = new List<string> { AppContext.BaseDirectory };
            others.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries));
            foreach (var entry in others)
            {
                string dir = entry.Trim().Trim('"');
                if (dir.Length == 0 || !seen.Add(dir.TrimEnd('\\'))) continue;
                if (SafeDirExists(dir)) yield return (dir, false);
            }
        }

        /// <summary>
        /// Null when every DLL is TensorRT 10.x and they're all the same version (<paramref name="common"/>), else what's wrong.
        /// A DLL without a readable version is compared as "unknown" and fails.
        /// </summary>
        public static string? VersionProblem(IReadOnlyDictionary<string, Version?> versions, out Version? common)
        {
            common = null;
            foreach (var (dll, version) in versions)
            {
                if (version == null) return $"{dll} has no version information.";
                if (version.Major != RequiredMajor) return $"{dll} is TensorRT {version.ToString(3)}; Whales needs TensorRT {RequiredMajor}.x.";
            }
            var distinct = versions.Values.Select(v => v!.ToString(3)).Distinct().ToList();
            if (distinct.Count > 1)
                return $"The DLLs come from different TensorRT versions ({string.Join(", ", distinct)}). Use one unzipped TensorRT folder.";
            common = versions.Values.FirstOrDefault();
            return null;
        }

        /// <summary>The DLL's file version (e.g. 10.9.0.34); null when it has none.</summary>
        public static Version? ReadVersion(string path)
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                if (info.FileMajorPart > 0)
                    return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
            }
            catch { }
            return null;
        }

        #endregion

        #region Picking a folder

        /// <summary>
        /// Folders to look in for the DLLs inside what the user picked: the folder itself, its bin and lib folders, and the
        /// same inside a single TensorRT-10.* folder (picking the folder the zip was unzipped into).
        /// </summary>
        public static List<string> CandidateDllFolders(string picked, Func<string, IEnumerable<string>> subfolders)
        {
            var list = new List<string> { picked, Path.Combine(picked, "bin"), Path.Combine(picked, "lib") };
            foreach (var sub in subfolders(picked).Where(s => Path.GetFileName(s).StartsWith("TensorRT", StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(Path.Combine(sub, "bin"));
                list.Add(Path.Combine(sub, "lib"));
                list.Add(sub);
            }
            return list;
        }

        /// <summary>"TensorRT-10.9.0.34.Windows.win10.cuda-12.8" names a CUDA 11 build? Then it's the wrong download.</summary>
        public static string? CudaBuildProblem(string path)
        {
            foreach (var segment in path.Split('\\', '/').Where(s => s.Contains("TensorRT", StringComparison.OrdinalIgnoreCase)))
            {
                var match = Regex.Match(segment, @"cuda[-_ ]?(\d+)", RegexOptions.IgnoreCase);
                if (!match.Success) continue;
                int major = int.Parse(match.Groups[1].Value);
                if (major != 12) return $"This is TensorRT for CUDA {major}. Whales uses CUDA 12: download the TensorRT 10 zip for CUDA 12.x.";
            }
            return null;
        }

        /// <summary>Finds the TensorRT 10 DLLs in a folder the user picked and checks them. Null with a reason when unusable.</summary>
        public static TensorRtSource? Inspect(string picked, out string? problem)
        {
            problem = null;
            if (!SafeDirExists(picked)) { problem = "That folder doesn't exist."; return null; }

            static IEnumerable<string> Subfolders(string dir)
            {
                try { return Directory.GetDirectories(dir); } catch { return Array.Empty<string>(); }
            }

            string? dllFolder = CandidateDllFolders(picked, Subfolders)
                .FirstOrDefault(dir => SafeDirExists(dir) && RequiredDlls.All(d => File.Exists(Path.Combine(dir, d))));
            if (dllFolder == null)
            {
                bool olderTensorRt = CandidateDllFolders(picked, Subfolders).Any(dir => File.Exists(Path.Combine(dir, "nvinfer.dll")) || File.Exists(Path.Combine(dir, "nvinfer_8.dll")));
                problem = olderTensorRt
                    ? "That's an older TensorRT. Whales needs TensorRT 10 (nvinfer_10.dll)."
                    : $"No TensorRT 10 DLLs there ({string.Join(", ", RequiredDlls)}). Pick the folder you unzipped TensorRT into.";
                return null;
            }

            if (CudaBuildProblem(dllFolder) is string cudaProblem) { problem = cudaProblem; return null; }

            var files = RequiredDlls.Select(d => Path.Combine(dllFolder, d)).ToList();
            try { files.AddRange(Directory.GetFiles(dllFolder, BuilderResourcePattern)); } catch { }

            // The builder resource DLLs are checked too when they carry a version (they must match nvinfer)
            var versions = RequiredDlls.ToDictionary(d => d, d => ReadVersion(Path.Combine(dllFolder, d)), StringComparer.OrdinalIgnoreCase);
            foreach (var resource in files.Skip(RequiredDlls.Length))
                if (ReadVersion(resource) is Version resourceVersion) versions[Path.GetFileName(resource)] = resourceVersion;
            if (VersionProblem(versions, out var version) is string versionProblem) { problem = versionProblem; return null; }
            long total = files.Sum(f => new FileInfo(f).Length);
            return new TensorRtSource(dllFolder, version!, files, total);
        }

        #endregion

        #region Copy

        public static long FreeSpace()
        {
            try { return new DriveInfo(Path.GetPathRoot(WhalesRoot) ?? "C:\\").AvailableFreeSpace; }
            catch { return long.MaxValue; }
        }

        /// <summary>
        /// Copies the DLLs into <see cref="InstallBin"/> (each through a .partial file, so a cancelled copy never leaves a
        /// broken DLL) and writes whales-tensorrt.json. Nothing else in the Whales folder is touched.
        /// </summary>
        public static async Task CopyAsync(TensorRtSource source, IProgress<(string File, long Done, long Total)> progress, CancellationToken ct)
        {
            Directory.CreateDirectory(InstallBin);
            long done = 0;
            var buffer = new byte[1 << 20];
            foreach (var file in source.Files)
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(file);
                string target = Path.Combine(InstallBin, name);
                long length = new FileInfo(file).Length;
                var existing = new FileInfo(target);
                if (existing.Exists && existing.Length == length && ReadVersion(target) == ReadVersion(file) && ReadVersion(file) != null)
                {
                    done += length;
                    progress.Report((name, done, source.TotalBytes));
                    continue;
                }

                string temp = target + ".partial";
                await using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
                await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
                {
                    int read;
                    long lastReport = 0;
                    while ((read = await input.ReadAsync(buffer, ct)) > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, read), ct);
                        done += read;
                        if (done - lastReport > 16_000_000) { progress.Report((name, done, source.TotalBytes)); lastReport = done; }
                    }
                }
                if (new FileInfo(temp).Length != length) throw new IOException($"{name} didn't copy completely.");
                try { File.Move(temp, target, overwrite: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    try { File.Delete(temp); } catch { }
                    throw new IOException($"{name} is in use. Restart Whales, then set up TensorRT again.");
                }
                progress.Report((name, done, source.TotalBytes));
            }

            var manifest = new Dictionary<string, object>
            {
                ["tensorrt"] = source.Version.ToString(),
                ["copiedFrom"] = source.DllFolder,
                ["files"] = source.Files.ToDictionary(f => Path.GetFileName(f), f => new FileInfo(f).Length)
            };
            File.WriteAllText(Path.Combine(InstallRoot, "whales-tensorrt.json"),
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        }

        #endregion

        #region Loading

        /// <summary>
        /// Right before a TensorRT session: puts the folder on this process's PATH (nvinfer loads its builder resource by
        /// name) and loads nvinfer, the ONNX parser and the plugins by full path in import order. Returns problems.
        /// </summary>
        public static List<string> PrepareForSession(TensorRtCheck check)
        {
            if (!check.Ready || check.Folder == null) return new List<string> { check.Problem ?? "TensorRT isn't set up." };
            CudaSetup.AddToProcessPath(new[] { check.Folder });
            return CudaSetup.Preload(RequiredDlls.Select(d => Path.Combine(check.Folder, d)));
        }

        /// <summary>
        /// Loads the DLLs (after the CUDA ones) and asks nvinfer for its version. Null when it works; needsRestart when
        /// another copy was already loaded into Whales.
        /// </summary>
        public static string? Test(TensorRtCheck check, out bool needsRestart, out string? loadedVersion)
        {
            needsRestart = false;
            loadedVersion = null;
            try
            {
                var cuda = CudaSetup.PrepareForSession();
                var problems = PrepareForSession(check);
                problems.InsertRange(0, cuda);
                if (problems.Count > 0)
                {
                    needsRestart = problems.Any(p => p.Contains("already loaded"));
                    return string.Join("; ", problems) + (needsRestart ? ". Restart Whales to use the new files." : ".");
                }

                IntPtr nvinfer = GetModuleHandle("nvinfer_10.dll");
                if (nvinfer == IntPtr.Zero) return "nvinfer_10.dll didn't load.";
                // extern "C" int32_t getInferLibVersion() from NvInferRuntimeBase.h: major * 10000 + minor * 100 + patch
                if (NativeLibrary.TryGetExport(nvinfer, "getInferLibVersion", out IntPtr export))
                {
                    int value = Marshal.GetDelegateForFunctionPointer<IntReturn>(export)();
                    loadedVersion = $"{value / 10000}.{value / 100 % 100}.{value % 100}";
                }
                return null;
            }
            catch (Exception ex)
            {
                return $"TensorRT couldn't load: {ex.Message}";
            }
        }

        private delegate int IntReturn();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string moduleName);

        #endregion

        #region Engine cache

        /// <summary>Keeps the newest engine folders and deletes older ones (only folders Whales named, never anything else).</summary>
        public static void PruneEngineCache(int keep = 16)
        {
            try
            {
                if (!Directory.Exists(CacheRoot)) return;
                var folders = new DirectoryInfo(CacheRoot).GetDirectories().Select(d => (d.Name, d.LastWriteTimeUtc));
                foreach (var name in Whales2.AILogic.SessionFactory.CacheFoldersToPrune(folders, keep))
                {
                    try { Directory.Delete(Path.Combine(CacheRoot, name), recursive: true); } catch { }
                }
            }
            catch { }
        }

        /// <summary>True when the folder already holds a built engine (the load is quick then).</summary>
        public static bool HasEngine(string folder)
        {
            try { return Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.engine").Any(); }
            catch { return false; }
        }

        #endregion

        private static bool SafeDirExists(string dir)
        {
            try { return dir.IndexOfAny(Path.GetInvalidPathChars()) < 0 && Directory.Exists(dir); }
            catch { return false; }
        }
    }
}
