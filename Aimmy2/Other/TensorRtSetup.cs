using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Whales2.Other
{
    /// <summary>
    /// Where usable TensorRT DLLs are (Whales' own copy or a folder on PATH), or why there are none. <see cref="Version"/>
    /// is null for TensorRT 10 DLLs that don't say which 10.x they are. <see cref="FromPackage"/>: Whales' own copy is
    /// the GitHub download of <see cref="TensorRtSetup.Package"/>.
    /// </summary>
    internal sealed record TensorRtCheck(bool Ready, string? Folder, Version? Version, bool OwnCopy, string? Problem,
        bool FromPackage = false, string? Fingerprint = null)
    {
        public string VersionText => Version?.ToString(3) ?? (Ready ? $"{TensorRtSetup.RequiredMajor}.x" : "unknown");
        public string ShortVersionText => Version?.ToString(2) ?? $"{TensorRtSetup.RequiredMajor}.x";

        /// <summary>What built engines and timing caches are kept under: the version, or for DLLs without one, which files they are.</summary>
        public string CacheId => Version != null ? VersionText : $"{TensorRtSetup.RequiredMajor}.x-{Fingerprint ?? "unknown"}";
    }

    /// <summary>The TensorRT DLLs found in a folder the user picked: where they are, their version (null: a 10.x that doesn't say) and what to copy.</summary>
    internal sealed record TensorRtSource(string DllFolder, Version? Version, IReadOnlyList<string> Files, long TotalBytes)
    {
        public string VersionText => Version?.ToString(3) ?? $"{TensorRtSetup.RequiredMajor}.x";
    }

    /// <summary>One file listed in whales-tensorrt.json (older records have no SHA-256).</summary>
    internal sealed record TensorRtRecordFile(long Size, string? Sha256);

    /// <summary>whales-tensorrt.json: which TensorRT is in Whales' own folder, where it came from and its files.</summary>
    internal sealed record TensorRtRecord(Version? Version, string? Source, IReadOnlyDictionary<string, TensorRtRecordFile> Files);

    /// <summary>A DLL that has to be replaced or removed is loaded by a running Whales.</summary>
    internal sealed class TensorRtInUseException : IOException
    {
        public TensorRtInUseException(string dll) : base($"{dll} is in use. Restart Whales, then set up TensorRT again.") { }
    }

    /// <summary>
    /// TensorRT for the CUDA build. The DLLs ONNX Runtime's TensorRT provider needs live in %LOCALAPPDATA%\Whales\tensorrt\bin:
    /// downloaded from Whales' GitHub release (TensorRtDownloader, every file pinned in <see cref="TensorRtPackage"/>) or
    /// copied from a TensorRT folder the user downloaded from NVIDIA. They're loaded by full path right before a TensorRT
    /// session, like the CUDA DLLs. A TensorRT 10 folder on PATH works too.
    /// </summary>
    internal static class TensorRtSetup
    {
        // onnxruntime_providers_tensorrt.dll (ONNX Runtime 1.32, CUDA 13 build) imports nvinfer_10 and nvonnxparser_10
        // (plus cuBLAS 13 and cuDNN 9, which CudaSetup provides) and loads nvinfer_plugin_10 at run time; nvinfer loads its
        // builder resource DLL by name when it builds an engine. TensorRT must be its CUDA 13 build (CudaBuildOfDll).
        public static readonly string[] RequiredDlls = { "nvinfer_10.dll", "nvonnxparser_10.dll", "nvinfer_plugin_10.dll" };
        public const string BuilderResourcePattern = "nvinfer_builder_resource*_10.dll";
        public const string DownloadPage = "https://developer.nvidia.com/tensorrt";
        public const int RequiredMajor = 10;
        public const string NotSetUp = "TensorRT isn't set up.";
        private const string CopiedSource = "Copied from a folder";
        /// <summary>whales-tensorrt.json's source for the TensorRT for CUDA 12 that Whales v2.6.8 to v2.10.0 downloaded.</summary>
        private const string LegacyCuda12Source = "GitHub tensorrt-10.16.1.11";

        private static readonly Regex TensorRtDll = new(@"^(nvinfer|nvonnxparser)\w*\.dll$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex FolderVersion = new(@"^TensorRT[-_ ]?(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex Define = new(@"^[ \t]*#[ \t]*define[ \t]+(\w+)[ \t]+(\w+)", RegexOptions.Multiline | RegexOptions.CultureInvariant);

        /// <summary>%LOCALAPPDATA%\Whales. Settable so tests never touch the real folder.</summary>
        internal static string WhalesRoot { get; set; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Whales");

        /// <summary>The files Whales downloads. Settable so tests can use their own.</summary>
        internal static TensorRtPackage Package { get; set; } = TensorRtPackage.Pinned;

        public static string InstallRoot => Path.Combine(WhalesRoot, "tensorrt");
        public static string InstallBin => Path.Combine(InstallRoot, "bin");
        public static string RecordPath => Path.Combine(InstallRoot, "whales-tensorrt.json");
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
                var check = own ? CheckOwnCopy(dir) : CheckFolder(dir);
                if (check.Ready) return check;
                firstProblem ??= own ? check.Problem : $"{dir}: {check.Problem}";
            }
            return NotReady(firstProblem ?? NotSetUp);
        }

        private static TensorRtCheck NotReady(string problem) => new(false, null, null, false, problem);

        /// <summary>
        /// Whales' own folder: whales-tensorrt.json says which TensorRT it is, and every file it lists must be there with
        /// its size (a quick check; the setup hashes them). For the GitHub download the listed files must be the pinned ones.
        /// </summary>
        private static TensorRtCheck CheckOwnCopy(string dir)
        {
            var record = ReadRecord();
            if (record == null || !RequiredDlls.All(record.Files.ContainsKey))
                return NotReady("Whales' TensorRT setup didn't finish. Set up TensorRT again.");
            foreach (var (name, file) in record.Files)
            {
                if (FileLength(Path.Combine(dir, name)) != file.Size)
                    return NotReady($"{name} in Whales' TensorRT folder is missing or has changed. Set up TensorRT again.");
            }

            bool fromPackage = record.Source == Package.Source;
            // An earlier Whales' download (TensorRT for CUDA 12) or a copied CUDA 12 build: TensorRT 10 is built per CUDA major.
            // The DLL says which; only when it can't be told does the source name the CUDA 12 download (v2.6.8 to v2.10.0).
            if (WrongCudaBuild(dir) is string wrongBuild) return NotReady(wrongBuild + " Set up TensorRT again.");
            if (!fromPackage && record.Source == LegacyCuda12Source && CudaBuildOfDll.TensorRt(dir) == null)
                return NotReady("Whales' TensorRT folder has the CUDA 12 download from an earlier version of Whales. Set up TensorRT again.");
            if (fromPackage)
            {
                foreach (var (name, file) in record.Files)
                {
                    var pin = Package.Find(name);
                    if (pin == null || pin.DllSize != file.Size || !string.Equals(pin.DllSha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
                        return NotReady($"{name} in Whales' TensorRT folder isn't the file Whales set up. Set up TensorRT again.");
                }
            }

            var version = record.Version;
            if (version != null && version.Major != RequiredMajor)
                return NotReady($"Whales' TensorRT folder has TensorRT {version.ToString(3)}; Whales needs TensorRT {RequiredMajor}.x. Set up TensorRT again.");
            return new TensorRtCheck(true, dir, version, true, null, fromPackage, version == null ? Fingerprint(dir) : null);
        }

        /// <summary>A folder on PATH or next to the app: the DLLs' version resources, else <see cref="FallbackVersion"/>.</summary>
        private static TensorRtCheck CheckFolder(string dir)
        {
            if (WrongCudaBuild(dir) is string wrongBuild) return NotReady(wrongBuild);
            var fallback = new Lazy<Version?>(() => FallbackVersion(dir));
            var versions = RequiredDlls.ToDictionary(d => d, d => ReadVersion(Path.Combine(dir, d)) ?? fallback.Value, StringComparer.OrdinalIgnoreCase);
            if (VersionProblem(versions, out var version) is string problem) return NotReady(problem);
            return new TensorRtCheck(true, dir, version, false, null, false, version == null ? Fingerprint(dir) : null);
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
        /// Null when every known version is TensorRT 10.x and they're all the same (<paramref name="common"/>, null when
        /// none is known), else what's wrong. A DLL whose version can't be told counts as some 10.x: its name says 10.
        /// </summary>
        public static string? VersionProblem(IReadOnlyDictionary<string, Version?> versions, out Version? common)
        {
            common = null;
            foreach (var (dll, version) in versions)
            {
                if (version != null && version.Major != RequiredMajor)
                    return $"{dll} is TensorRT {Label(version)}; Whales needs TensorRT {RequiredMajor}.x.";
            }
            var known = versions.Values.Where(v => v != null).Select(v => Label(v!)).Distinct().ToList();
            if (known.Count > 1)
                return $"The DLLs come from different TensorRT versions ({string.Join(", ", known)}). Use one unzipped TensorRT folder.";
            common = versions.Values.FirstOrDefault(v => v != null);
            return null;
        }

        private static string Label(Version version) => version.ToString(version.Build < 0 ? 2 : 3);

        /// <summary>The DLL's file version (e.g. 10.9.0.34); null when it has none (NVIDIA's TensorRT 10.16 DLLs have none).</summary>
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

        /// <summary>"10.16.1.11" as a four-part version; null when it isn't one.</summary>
        public static Version? ParseVersion(string? text)
        {
            if (string.IsNullOrWhiteSpace(text) || !Version.TryParse(text.Trim(), out var v)) return null;
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
        }

        /// <summary>
        /// For DLLs without a version resource: include\NvInferVersion.h next to their folder (NVIDIA's zip has bin and
        /// include side by side), else a "TensorRT-10.16.1.11" folder name in the path. Null when neither says.
        /// </summary>
        public static Version? FallbackVersion(string dllFolder)
        {
            foreach (var header in new[] { Path.Combine(dllFolder, "..", "include", "NvInferVersion.h"), Path.Combine(dllFolder, "include", "NvInferVersion.h") })
            {
                try
                {
                    var info = new FileInfo(header);
                    if (info.Exists && info.Length < 1_000_000 && ParseVersionHeader(File.ReadAllText(info.FullName)) is { } version) return version;
                }
                catch { }
            }
            try { return FolderNameVersion(Path.GetFullPath(dllFolder)); }
            catch { return null; }
        }

        /// <summary>
        /// The version NvInferVersion.h defines: NV_TENSORRT_MAJOR, _MINOR, _PATCH and _BUILD, as numbers or, as in
        /// TensorRT 10, through other macros (NV_TENSORRT_MAJOR TRT_MAJOR_ENTERPRISE). Null when they aren't there.
        /// </summary>
        public static Version? ParseVersionHeader(string text)
        {
            var defines = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match m in Define.Matches(text)) defines.TryAdd(m.Groups[1].Value, m.Groups[2].Value);

            int? Resolve(string name)
            {
                for (int hop = 0; hop < 8; hop++)
                {
                    if (!defines.TryGetValue(name, out var value)) return null;
                    if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number)) return number;
                    name = value;
                }
                return null;
            }

            if (Resolve("NV_TENSORRT_MAJOR") is not int major || Resolve("NV_TENSORRT_MINOR") is not int minor ||
                Resolve("NV_TENSORRT_PATCH") is not int patch)
                return null;
            return new Version(major, minor, patch, Resolve("NV_TENSORRT_BUILD") ?? 0);
        }

        /// <summary>The version in a "TensorRT-10.16.1.11..." folder name (NVIDIA's naming), the deepest one in the path.</summary>
        public static Version? FolderNameVersion(string path)
        {
            var segments = path.Split('\\', '/', StringSplitOptions.RemoveEmptyEntries);
            for (int i = segments.Length - 1; i >= 0; i--)
            {
                var match = FolderVersion.Match(segments[i]);
                if (!match.Success) continue;
                if (int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int major) &&
                    int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int minor) &&
                    int.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int patch))
                {
                    int build = match.Groups[4].Success && int.TryParse(match.Groups[4].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int b) ? b : 0;
                    return new Version(major, minor, patch, build);
                }
            }
            return null;
        }

        /// <summary>Tells copies of TensorRT DLLs without a known version apart (size and time of each), so an engine built with one isn't reused with another.</summary>
        private static string Fingerprint(string dir)
        {
            var identity = new StringBuilder();
            foreach (var dll in RequiredDlls)
            {
                try
                {
                    var file = new FileInfo(Path.Combine(dir, dll));
                    identity.Append(dll).Append('|').Append(file.Length).Append('|').Append(file.LastWriteTimeUtc.Ticks).Append(';');
                }
                catch { }
            }
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToString())))[..8].ToLowerInvariant();
        }

        #endregion

        #region Record (whales-tensorrt.json)

        /// <summary>whales-tensorrt.json, or null when it's missing or unreadable.</summary>
        internal static TensorRtRecord? ReadRecord()
        {
            try
            {
                var info = new FileInfo(RecordPath);
                if (!info.Exists || info.Length > 1_000_000) return null;
                using var doc = JsonDocument.Parse(File.ReadAllText(RecordPath));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                string? source = Text(root, "source") ?? (Text(root, "copiedFrom") != null ? CopiedSource : null);
                if (!root.TryGetProperty("files", out var list) || list.ValueKind != JsonValueKind.Object) return null;

                var files = new Dictionary<string, TensorRtRecordFile>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in list.EnumerateObject())
                {
                    if (!DownloadRules.IsSafeFileName(entry.Name) || !entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return null;
                    var value = entry.Value;
                    // Older records: "name": size. Newer: "name": { "size": ..., "sha256": ... }
                    if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long plain))
                        files[entry.Name] = new TensorRtRecordFile(plain, null);
                    else if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("size", out var size) &&
                             size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out long length))
                        files[entry.Name] = new TensorRtRecordFile(length, Text(value, "sha256"));
                    else
                        return null;
                }
                return new TensorRtRecord(ParseVersion(Text(root, "tensorrt")), source, files);
            }
            catch
            {
                return null;
            }
        }

        private static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        internal static void WriteRecord(string? version, string source, string? copiedFrom, IEnumerable<(string Name, long Size, string Sha256)> files)
        {
            var data = new Dictionary<string, object?>
            {
                ["tensorrt"] = version,
                ["source"] = source,
            };
            if (copiedFrom != null) data["copiedFrom"] = copiedFrom;
            data["files"] = files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                                 .ToDictionary(f => f.Name, f => new Dictionary<string, object> { ["size"] = f.Size, ["sha256"] = f.Sha256.ToLowerInvariant() });
            Directory.CreateDirectory(InstallRoot);
            string temp = RecordPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, RecordPath, overwrite: true);
        }

        /// <summary>
        /// Replaces the first DLL of a run. The record stops vouching for the folder once a file changes, but if that first
        /// file is locked (the DLLs are loaded), nothing changed, so the record is put back and the copy that worked keeps working.
        /// </summary>
        internal static void MoveFirstIntoPlace(string temp, string target, string dll)
        {
            string aside = RecordPath + ".aside";
            bool hadRecord = File.Exists(RecordPath);
            if (hadRecord)
            {
                try { File.Move(RecordPath, aside, overwrite: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"Windows didn't let Whales change {RecordPath}.", ex);
                }
            }
            try { MoveIntoPlace(temp, target, dll); }
            catch (TensorRtInUseException)
            {
                if (hadRecord) { try { File.Move(aside, RecordPath, overwrite: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
                throw;
            }
            TryDelete(aside);
        }

        /// <summary>Before files in Whales' folder change: without a record, a half-changed folder is never used.</summary>
        internal static void DeleteRecord()
        {
            try { if (File.Exists(RecordPath)) File.Delete(RecordPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"Windows didn't let Whales change {RecordPath}.", ex);
            }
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

        /// <summary>"TensorRT-10.16.1.11.Windows.amd64.cuda-12.9" names a CUDA 12 build? Then it's the wrong download.</summary>
        public static string? CudaBuildProblem(string path)
        {
            foreach (var segment in path.Split('\\', '/').Where(s => s.Contains("TensorRT", StringComparison.OrdinalIgnoreCase)))
            {
                var match = Regex.Match(segment, @"cuda[-_ ]?(\d+)", RegexOptions.IgnoreCase);
                if (!match.Success) continue;
                int major = int.Parse(match.Groups[1].Value);
                if (major != CudaSetup.CudaMajor)
                    return $"This is TensorRT for CUDA {major}. Whales uses CUDA {CudaSetup.CudaMajor}: download the TensorRT 10 zip for CUDA {CudaSetup.CudaMajor}.x.";
            }
            return null;
        }

        /// <summary>
        /// nvinfer_10.dll in the folder is built for another CUDA major than Whales' (TensorRT's CUDA 12 and CUDA 13 builds
        /// share file names; the nvrtc name inside tells them apart). Null when it matches or can't be told.
        /// </summary>
        public static string? WrongCudaBuild(string dir) =>
            CudaBuildOfDll.TensorRt(dir) is int major && major != CudaSetup.CudaMajor
                ? $"This TensorRT is built for CUDA {major}, and Whales uses CUDA {CudaSetup.CudaMajor}."
                : null;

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
            if (WrongCudaBuild(dllFolder) is string wrongBuild)
            {
                problem = wrongBuild + $" Download the TensorRT 10 zip for CUDA {CudaSetup.CudaMajor}.x.";
                return null;
            }

            var files = RequiredDlls.Select(d => Path.Combine(dllFolder, d)).ToList();
            try { files.AddRange(Directory.GetFiles(dllFolder, BuilderResourcePattern)); } catch { }

            // The builder resource DLLs are checked too when they carry a version (they must match nvinfer)
            var fallback = new Lazy<Version?>(() => FallbackVersion(dllFolder));
            var versions = RequiredDlls.ToDictionary(d => d, d => ReadVersion(Path.Combine(dllFolder, d)) ?? fallback.Value, StringComparer.OrdinalIgnoreCase);
            foreach (var resource in files.Skip(RequiredDlls.Length))
                if (ReadVersion(resource) is Version resourceVersion) versions[Path.GetFileName(resource)] = resourceVersion;
            if (VersionProblem(versions, out var version) is string versionProblem) { problem = versionProblem; return null; }
            long total = files.Sum(f => new FileInfo(f).Length);
            return new TensorRtSource(dllFolder, version, files, total);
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
        /// broken DLL), removes other TensorRT DLLs there and writes whales-tensorrt.json. Nothing else is touched.
        /// </summary>
        public static async Task CopyAsync(TensorRtSource source, IProgress<(string File, long Done, long Total)> progress, CancellationToken ct)
        {
            Directory.CreateDirectory(InstallBin);
            long done = 0;
            var buffer = new byte[1 << 20];
            var copied = new List<(string Name, long Size, string Sha256)>();
            bool recordDropped = false;
            foreach (var file in source.Files)
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(file);
                string target = Path.Combine(InstallBin, name);
                string temp = target + ".partial";
                long length = new FileInfo(file).Length;
                string hash;
                try
                {
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    await using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
                    await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
                    {
                        int read;
                        long lastReport = 0;
                        while ((read = await input.ReadAsync(buffer, ct)) > 0)
                        {
                            sha.AppendData(buffer, 0, read);
                            await output.WriteAsync(buffer.AsMemory(0, read), ct);
                            done += read;
                            if (done - lastReport > 16_000_000) { progress.Report((name, done, source.TotalBytes)); lastReport = done; }
                        }
                    }
                    if (new FileInfo(temp).Length != length) throw new IOException($"{name} didn't copy completely.");
                    hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();

                    // The same file already there (maybe loaded right now) stays as it is
                    if (FileLength(target) != length || await Sha256OfFileAsync(target, ct) != hash)
                    {
                        if (recordDropped) MoveIntoPlace(temp, target, name);
                        else { MoveFirstIntoPlace(temp, target, name); recordDropped = true; }
                    }
                }
                finally
                {
                    TryDelete(temp);
                }
                copied.Add((name, length, hash));
                progress.Report((name, done, source.TotalBytes));
            }

            if (!recordDropped) DeleteRecord();
            DeleteStrays(copied.Select(c => c.Name));
            WriteRecord(source.Version?.ToString(), CopiedSource, source.DllFolder, copied);
        }

        /// <summary>Moves a checked .partial file over the DLL; a DLL that's loaded can't be replaced.</summary>
        internal static void MoveIntoPlace(string temp, string target, string dll)
        {
            try { File.Move(temp, target, overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new TensorRtInUseException(dll);
            }
        }

        /// <summary>
        /// Removes TensorRT DLLs in Whales' folder that aren't part of the set just put there (nvinfer would load another
        /// version's builder resource by name) and .partial files left by a run that was stopped.
        /// </summary>
        internal static void DeleteStrays(IEnumerable<string> keep)
        {
            if (!Directory.Exists(InstallBin)) return;
            var keepSet = new HashSet<string>(keep, StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.GetFiles(InstallBin))
            {
                string name = Path.GetFileName(path);
                bool stray = TensorRtDll.IsMatch(name) && !keepSet.Contains(name);
                bool partial = name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase);
                if (!stray && !partial) continue;
                try { File.Delete(path); }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && stray)
                {
                    throw new TensorRtInUseException(name);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        internal static async Task<string> Sha256OfFileAsync(string path, CancellationToken ct)
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
        }

        /// <summary>The file's size, or null when it isn't there.</summary>
        internal static long? FileLength(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? info.Length : null;
            }
            catch { return null; }
        }

        internal static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        #endregion

        #region Loading

        /// <summary>
        /// Right before a TensorRT session: puts the folder on this process's PATH (nvinfer loads its builder resource by
        /// name) and loads nvinfer, the ONNX parser and the plugins by full path in import order. Returns problems.
        /// </summary>
        public static List<string> PrepareForSession(TensorRtCheck check)
        {
            if (!check.Ready || check.Folder == null) return new List<string> { check.Problem ?? NotSetUp };
            // First on PATH even if it's there already: nvinfer loads its builder resource by bare name, and an earlier
            // folder (e.g. a CUDA 12 TensorRT that Check skipped) would hand it the wrong build's
            CudaSetup.AddToProcessPath(new[] { check.Folder }, moveToFront: true);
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
