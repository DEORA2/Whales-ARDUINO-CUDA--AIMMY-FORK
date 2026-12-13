using Whales2.Other;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Other
{
    /// <summary>
    /// What "Install when I close Whales" keeps next to the downloaded zip (update.json), so the install on exit, or
    /// at the next start, can tell whether the zip still fits this Whales folder.
    /// </summary>
    /// <param name="AppDir">The Whales folder it was downloaded for.</param>
    /// <param name="FromBuild">The build that was running when it was downloaded; differs from <paramref name="Build"/> for Switch build.</param>
    /// <param name="OrtAtDownload">The ONNX Runtime the folder had when an app-only zip was picked for it.</param>
    /// <param name="Sha256">Of the zip as downloaded (after it matched GitHub's checksum, when GitHub gave one).</param>
    /// <param name="Attempts">Installs started from this stage; each one is counted before its script starts.</param>
    /// <param name="LastAttemptPid">The Whales process that started the last install, which waits for it to exit.</param>
    /// <param name="ScriptPid">The last install's script (cmd), so a Whales started while it copies can tell it's still running.</param>
    /// <param name="ScriptStartedUtc">When that script started: a later process that got its id isn't it.</param>
    internal sealed record StagedUpdateManifest(
        string AppDir,
        string FromVersion,
        string FromBuild,
        string ToVersion,
        string Build,
        bool AppOnly,
        string? OrtAtDownload,
        string AssetName,
        long Size,
        string Sha256,
        DateTime StagedUtc,
        int Attempts = 0,
        DateTime? LastAttemptUtc = null,
        int? LastAttemptPid = null,
        int? ScriptPid = null,
        DateTime? ScriptStartedUtc = null)
    {
        public bool IsSwitch => !string.Equals(Build, FromBuild, StringComparison.OrdinalIgnoreCase);

        /// <summary>The download this stage holds, in the shape UpdateManager.Unpack checks.</summary>
        public BuildDownload ToDownload() => new(Build, new ReleaseAsset(AssetName, "", Size), AppOnly);
    }

    /// <summary>This Whales as it is now, to check a stage against.</summary>
    /// <param name="BuildInFolder">ReleaseBuilds.BuildInFolder of the app folder.</param>
    /// <param name="InstalledOrt">UpdateManager.InstalledOrtVersion of the app folder.</param>
    internal readonly record struct StageEnvironment(string AppDir, string Version, string Build, string? BuildInFolder, string? InstalledOrt);

    internal enum StageProblem
    {
        None,
        /// <summary>No manifest, or one with missing or impossible values.</summary>
        Unreadable,
        /// <summary>Downloaded for another Whales folder.</summary>
        OtherFolder,
        /// <summary>The update isn't newer than what's installed now.</summary>
        NotNewer,
        /// <summary>A different build is running now (or, for a switch, the folder isn't the build it switches from any more).</summary>
        BuildChanged,
        /// <summary>A switch, but Whales was updated since it was downloaded.</summary>
        VersionChanged,
        /// <summary>An app-only zip, but the folder's ONNX Runtime isn't the one it was made for any more.</summary>
        RuntimeChanged,
        ZipMissing,
        /// <summary>The zip's size or SHA-256 isn't what was downloaded.</summary>
        ZipChanged,
        /// <summary>Installs from it were started before and didn't finish.</summary>
        TooManyAttempts,
        /// <summary>An install from it started moments ago and may still be copying: leave it alone.</summary>
        InstallUnderWay
    }

    /// <summary>
    /// The staged update: a verified zip in %LOCALAPPDATA%\Whales\update\&lt;folder key&gt;\ with its manifest, waiting
    /// to be installed when Whales closes (or at the next start, when Whales was closed without a chance to). Each
    /// Whales folder gets its own stage, so two copies of Whales on one PC never install each other's updates.
    /// </summary>
    internal static class StagedUpdate
    {
        public const int MaxAttempts = 2;
        /// <summary>How long after an install started its script may still be copying files.</summary>
        public static readonly TimeSpan InstallWindow = TimeSpan.FromMinutes(3);

        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

        /// <summary>%LOCALAPPDATA%\Whales\update, next to Whales' CUDA copy (or WHALES_UPDATE_DIR).</summary>
        public static string Root =>
            Environment.GetEnvironmentVariable("WHALES_UPDATE_DIR") is { Length: > 0 } custom
                ? Path.GetFullPath(custom)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Whales", "update");

        public static string DirFor(string appDir) => Path.Combine(Root, Key(appDir));
        public static string ZipIn(string stageDir) => Path.Combine(stageDir, "update.zip");
        public static string ManifestIn(string stageDir) => Path.Combine(stageDir, "update.json");
        public static string FilesIn(string stageDir) => Path.Combine(stageDir, "files");

        /// <summary>Held by the Whales process that checks, unpacks and installs this folder's stage (StageLock).</summary>
        public static string LockFor(string appDir) => DirFor(appDir) + ".lock";

        /// <summary>
        /// Left by a Whales that was opened while the stage was being installed, and so closed again at once: the
        /// install (its script, or the Whales that was installing) starts Whales when it's done. Next to the stage
        /// folder, not in it, so it outlives a stage that's removed; the script finds it as "%~5.start".
        /// </summary>
        public static string StartRequestFor(string appDir) => DirFor(appDir) + ".start";

        public static string NormalizeDir(string dir) => Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        public static bool SameDir(string a, string b)
        {
            try { return string.Equals(NormalizeDir(a), NormalizeDir(b), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        /// <summary>True when <paramref name="inner"/> is <paramref name="outer"/> or a folder inside it.</summary>
        public static bool IsSameOrInside(string inner, string outer)
        {
            try
            {
                string i = NormalizeDir(inner), o = NormalizeDir(outer);
                return i.Equals(o, StringComparison.OrdinalIgnoreCase) ||
                       i.StartsWith(o + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch { return true; }
        }

        /// <summary>A short, stable folder name for an app folder (Windows paths compare case-insensitively).</summary>
        public static string Key(string appDir)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeDir(appDir).ToUpperInvariant()));
            return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        }

        /// <summary>
        /// Whether the manifest still fits this Whales (the zip itself is checked by <see cref="CheckZip"/>).
        /// <paramref name="processId"/>: this process; an install another Whales started moments ago may still be copying.
        /// </summary>
        public static StageProblem Check(StagedUpdateManifest? m, StageEnvironment env, DateTime nowUtc, int processId)
        {
            if (m == null || !IsComplete(m)) return StageProblem.Unreadable;
            if (!SameDir(m.AppDir, env.AppDir)) return StageProblem.OtherFolder;
            if (m.LastAttemptUtc is DateTime last && m.LastAttemptPid != processId && nowUtc - last >= TimeSpan.Zero && nowUtc - last < InstallWindow)
                return StageProblem.InstallUnderWay;
            if (m.Attempts >= MaxAttempts) return StageProblem.TooManyAttempts;

            if (m.IsSwitch)
            {
                // A switch installs the other build of the release it was offered with: it only fits the Whales it
                // was offered to (that version, still the build it switches from)
                if (m.AppOnly) return StageProblem.Unreadable;   // switches always take the full zip
                if (!Same(env.Build, m.FromBuild)) return StageProblem.BuildChanged;
                if (UpdateManager.CompareVersions(env.Version, m.FromVersion) != 0) return StageProblem.VersionChanged;
            }
            else
            {
                if (!Same(env.Build, m.Build)) return StageProblem.BuildChanged;
                if (UpdateManager.CompareVersions(m.ToVersion, env.Version) <= 0) return StageProblem.NotNewer;
            }

            if (m.AppOnly && (!Same(env.BuildInFolder, m.Build) || env.InstalledOrt == null || !Same(env.InstalledOrt, m.OrtAtDownload)))
                return StageProblem.RuntimeChanged;
            return StageProblem.None;
        }

        /// <param name="actualSize">The zip's length, or null when it isn't there.</param>
        /// <param name="actualSha256">The zip's SHA-256 in hex, or null when it wasn't hashed (size check only).</param>
        public static StageProblem CheckZip(StagedUpdateManifest m, long? actualSize, string? actualSha256)
        {
            if (actualSize == null) return StageProblem.ZipMissing;
            if (actualSize != m.Size) return StageProblem.ZipChanged;
            if (actualSha256 != null && !string.Equals(actualSha256, m.Sha256, StringComparison.OrdinalIgnoreCase)) return StageProblem.ZipChanged;
            return StageProblem.None;
        }

        /// <summary>Problems that may clear up on their own: the stage is kept for them.</summary>
        public static bool KeepsStage(StageProblem problem) => problem is StageProblem.None or StageProblem.InstallUnderWay;

        /// <summary>The install script started from this stage is still running: it may be copying, or showing why it couldn't.</summary>
        public static bool ScriptAlive(StagedUpdateManifest? m)
        {
            if (m?.ScriptPid is not int pid || m.ScriptStartedUtc is not DateTime started) return false;
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited) return false;
                return Math.Abs((process.StartTime.ToUniversalTime() - started.ToUniversalTime()).TotalSeconds) < 2;
            }
            catch (ArgumentException) { return false; }            // no process with that id
            catch (InvalidOperationException) { return false; }    // it ended meanwhile
            catch { return true; }                                 // can't look at it (started as administrator): it may be the script
        }

        public static string Describe(StageProblem problem) => problem switch
        {
            StageProblem.None => "It's ready to install.",
            StageProblem.Unreadable => "Its details couldn't be read.",
            StageProblem.OtherFolder => "It was downloaded for another Whales folder.",
            StageProblem.NotNewer => "This Whales is already that version or newer.",
            StageProblem.BuildChanged => "This Whales is a different build now.",
            StageProblem.VersionChanged => "Whales was updated since it was downloaded.",
            StageProblem.RuntimeChanged => "It only has the app files, and this folder's ONNX Runtime changed since it was downloaded.",
            StageProblem.ZipMissing => "The downloaded file is gone.",
            StageProblem.ZipChanged => "The downloaded file changed since it was checked.",
            StageProblem.TooManyAttempts => "Installing it didn't work before.",
            StageProblem.InstallUnderWay => "It's being installed right now.",
            _ => problem.ToString()
        };

        private static bool Same(string? a, string? b) => a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static bool IsComplete(StagedUpdateManifest m) =>
            !string.IsNullOrWhiteSpace(m.AppDir) && !string.IsNullOrWhiteSpace(m.FromVersion) && !string.IsNullOrWhiteSpace(m.FromBuild) &&
            !string.IsNullOrWhiteSpace(m.ToVersion) && !string.IsNullOrWhiteSpace(m.Build) && !string.IsNullOrWhiteSpace(m.AssetName) &&
            m.Size > 0 && m.Sha256 is { Length: 64 } && m.Sha256.All(Uri.IsHexDigit) && m.Attempts >= 0 &&
            ReleaseBuilds.All.Contains(m.Build, StringComparer.OrdinalIgnoreCase) &&
            ReleaseBuilds.All.Contains(m.FromBuild, StringComparer.OrdinalIgnoreCase);

        #region Files

        public static string Serialize(StagedUpdateManifest m) => JsonSerializer.Serialize(m, Json);

        public static StagedUpdateManifest? Deserialize(string json)
        {
            try { return JsonSerializer.Deserialize<StagedUpdateManifest>(json, Json); }
            catch { return null; }
        }

        public static StagedUpdateManifest? Load(string stageDir)
        {
            try
            {
                string path = ManifestIn(stageDir);
                return File.Exists(path) ? Deserialize(File.ReadAllText(path)) : null;
            }
            catch { return null; }
        }

        /// <summary>Writes the manifest through a temporary file, so a crash never leaves half a manifest.</summary>
        public static void Save(string stageDir, StagedUpdateManifest m)
        {
            Directory.CreateDirectory(stageDir);
            string path = ManifestIn(stageDir), temp = path + ".tmp";
            File.WriteAllText(temp, Serialize(m));
            File.Move(temp, path, overwrite: true);
        }

        /// <summary>Removes a stage (best effort).</summary>
        public static void Delete(string stageDir)
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true); } catch { }
        }

        /// <summary>Asks the install that's under way to start Whales when it's done (best effort).</summary>
        public static void RequestStart(string appDir)
        {
            try
            {
                string path = StartRequestFor(appDir);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, DateTime.UtcNow.ToString("O"));
            }
            catch { }
        }

        /// <summary>Removes the start request; true when there was one.</summary>
        public static bool TakeStartRequest(string appDir)
        {
            try
            {
                string path = StartRequestFor(appDir);
                if (!File.Exists(path)) return false;
                File.Delete(path);
                return true;
            }
            catch { return false; }
        }

        public static string Sha256OfFile(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        /// <summary>
        /// Loads and checks the stage in <paramref name="stageDir"/>. <paramref name="hash"/>: also re-hash the zip
        /// (otherwise only its size is checked). Never throws.
        /// </summary>
        public static StageProblem Validate(string stageDir, StageEnvironment env, bool hash, out StagedUpdateManifest? manifest)
        {
            manifest = Load(stageDir);
            var problem = Check(manifest, env, DateTime.UtcNow, Environment.ProcessId);
            if (problem != StageProblem.None || manifest == null) return problem;
            try
            {
                var zip = new FileInfo(ZipIn(stageDir));
                long? size = zip.Exists ? zip.Length : null;
                string? sha = hash && size == manifest.Size ? Sha256OfFile(zip.FullName) : null;
                return CheckZip(manifest, size, sha);
            }
            catch
            {
                return StageProblem.ZipMissing;
            }
        }

        /// <summary>This Whales as it is now.</summary>
        public static StageEnvironment CurrentEnvironment()
        {
            string appDir = UpdateManager.AppDir;
            return new StageEnvironment(appDir, AppInfo.Version, AppInfo.Build, ReleaseBuilds.BuildInFolder(appDir), UpdateManager.InstalledOrtVersion(appDir));
        }

        #endregion
    }
}
