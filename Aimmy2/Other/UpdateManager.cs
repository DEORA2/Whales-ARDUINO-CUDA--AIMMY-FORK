using Whales2.Other;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Windows;

namespace Other
{
    internal enum UpdateCheckOutcome { Available, UpToDate, Newer, Failed }

    /// <summary>The result of an update check. <see cref="Builds"/> has an entry per build ("CUDA", "DirectML"); null means the release doesn't have it.</summary>
    internal sealed record UpdateCheck(
        UpdateCheckOutcome Outcome,
        string CurrentVersion,
        string? LatestVersion,
        string? ReleaseUrl,
        IReadOnlyDictionary<string, BuildDownload?> Builds,
        string? Error);

    internal readonly record struct DownloadProgress(long Done, long Total, double BytesPerSecond);

    /// <summary>
    /// Checks this fork's GitHub releases for a newer version and installs the build the user picks (CUDA or
    /// DirectML): downloads its zip, checks it against GitHub's SHA-256, unpacks it, and has a small script copy it
    /// over the app folder after Whales closes, then start it again. The bin folder with models and settings isn't
    /// in the zips, so it is kept. The animated window around this is MainWindow.Update.cs.
    /// </summary>
    internal sealed class UpdateManager : IDisposable
    {
        private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

        // No overall timeout: a full zip can take a while on a slow line. Header and stall timeouts instead.
        private readonly HttpClient client = new() { Timeout = Timeout.InfiniteTimeSpan };

        public UpdateManager()
        {
            client.DefaultRequestHeaders.Add("User-Agent", "Whales2");
        }

        internal static string AppDir => Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        internal static string ZipPath => Path.Combine(Path.GetTempPath(), "WhalesUpdate.zip");
        internal static string ExtractPath => Path.Combine(Path.GetTempPath(), "WhalesUpdate");

        /// <summary>
        /// The installed ONNX Runtime as "major.minor.build.revision" (e.g. 1.23.20251021.3), from the native DLL
        /// next to the app; null if it can't be read.
        /// </summary>
        internal static string? InstalledOrtVersion(string appDir)
        {
            try
            {
                string dll = Path.Combine(appDir, "runtimes", "win-x64", "native", "onnxruntime.dll");
                if (!File.Exists(dll)) return null;
                return ReleaseBuilds.NormalizeOrtVersion(FileVersionInfo.GetVersionInfo(dll).FileVersion);
            }
            catch
            {
                return null;
            }
        }

        internal static int CompareVersions(string currentVersion, string latestVersion)
        {
            currentVersion = currentVersion.TrimStart('v', 'V');
            latestVersion = latestVersion.TrimStart('v', 'V');

            if (Version.TryParse(currentVersion, out var current) && Version.TryParse(latestVersion, out var latest))
                return current.CompareTo(latest);

            return string.Compare(currentVersion, latestVersion, StringComparison.OrdinalIgnoreCase);
        }

        internal static string FormatSize(long bytes)
        {
            double mb = bytes / (1024.0 * 1024.0);
            return mb < 10 ? $"{mb:0.0} MB" : $"{mb:0} MB";
        }

        public async Task<UpdateCheck> CheckAsync(string currentVersion)
        {
            var none = new Dictionary<string, BuildDownload?>();
            LatestRelease latest;
            try
            {
                using var github = new GithubManager();
                latest = await github.GetLatestRelease(AppInfo.RepoOwner, AppInfo.RepoName);
            }
            catch (Exception ex)
            {
                return new UpdateCheck(UpdateCheckOutcome.Failed, currentVersion, null, null, none, ex.Message);
            }

            string page = Uri.TryCreate(latest.PageUrl, UriKind.Absolute, out var url) && url.Host.EndsWith("github.com", StringComparison.OrdinalIgnoreCase)
                ? latest.PageUrl : AppInfo.ReleaseUrl(latest.Tag);
            // An app-only zip only fits a folder that really has this build's ONNX Runtime (one that lost files to a
            // failed update gets the full zip). Worked out for every outcome, so Switch build can use it too.
            string? ort = ReleaseBuilds.BuildInFolder(AppDir) == AppInfo.Build ? InstalledOrtVersion(AppDir) : null;
            var builds = ReleaseBuilds.All.ToDictionary(b => b, b => ReleaseBuilds.Choose(latest.Assets, b, AppInfo.Build, ort));

            int comparison = CompareVersions(currentVersion, latest.Tag);
            if (comparison == 0) return new UpdateCheck(UpdateCheckOutcome.UpToDate, currentVersion, latest.Tag, page, builds, null);
            if (comparison > 0) return new UpdateCheck(UpdateCheckOutcome.Newer, currentVersion, latest.Tag, page, builds, null);

            if (builds.Values.All(b => b == null))
                return new UpdateCheck(UpdateCheckOutcome.Failed, currentVersion, latest.Tag, page, none, $"Release {latest.Tag} has no download attached.");
            return new UpdateCheck(UpdateCheckOutcome.Available, currentVersion, latest.Tag, page, builds, null);
        }

        /// <summary>Downloads an asset to <paramref name="path"/>, reporting progress, and checks its size.</summary>
        public async Task DownloadAsync(ReleaseAsset asset, string path, IProgress<DownloadProgress> progress, CancellationToken token)
        {
            using var headers = CancellationTokenSource.CreateLinkedTokenSource(token);
            headers.CancelAfter(HeaderTimeout);
            HttpResponseMessage response;
            try
            {
                response = await client.GetAsync(new Uri(asset.Url), HttpCompletionOption.ResponseHeadersRead, headers.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException($"GitHub didn't answer within {HeaderTimeout.TotalSeconds:0} seconds.");
            }

            long done = 0;
            using (response)
            {
                response.EnsureSuccessStatusCode();
                long total = response.Content.Headers.ContentLength ?? asset.Size;
                await using var stream = await response.Content.ReadAsStreamAsync(token);
                await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true);

                var buffer = new byte[1 << 16];
                var clock = Stopwatch.StartNew();
                long lastReport = -1;
                while (true)
                {
                    int read;
                    using (var stall = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        stall.CancelAfter(StallTimeout);
                        try
                        {
                            read = await stream.ReadAsync(buffer, stall.Token);
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested)
                        {
                            throw new TimeoutException($"The download stopped for {StallTimeout.TotalSeconds:0} seconds.");
                        }
                    }
                    if (read == 0) break;
                    await file.WriteAsync(buffer.AsMemory(0, read), token);
                    done += read;

                    long now = clock.ElapsedMilliseconds;
                    if (now - lastReport >= 100)
                    {
                        lastReport = now;
                        progress.Report(new DownloadProgress(done, total, now > 0 ? done * 1000.0 / now : 0));
                    }
                }
                progress.Report(new DownloadProgress(done, total, 0));
            }

            if (done != asset.Size)
                throw new InvalidDataException($"The download is {done:N0} bytes, but GitHub says the file is {asset.Size:N0}.");
        }

        /// <summary>Checks the download against GitHub's SHA-256. Returns what was checked, for the window.</summary>
        public static async Task<string> VerifyAsync(ReleaseAsset asset, string path, CancellationToken token)
        {
            string? expected = ReleaseBuilds.Sha256FromDigest(asset.Digest);
            if (expected == null) return "Size matches (GitHub gave no checksum)";
            string actual = await ReleaseBuilds.Sha256OfFileAsync(path, token);
            if (actual != expected)
                throw new InvalidDataException("The download doesn't match GitHub's SHA-256 checksum, so it wasn't installed. Try again.");
            return "SHA-256 matches";
        }

        /// <summary>Like <see cref="VerifyAsync"/>, but always hashes the file, and returns its SHA-256 too (for a staged update).</summary>
        public static async Task<(string Checked, string Sha256)> VerifyAndHashAsync(ReleaseAsset asset, string path, CancellationToken token)
        {
            string actual = await ReleaseBuilds.Sha256OfFileAsync(path, token);
            string? expected = ReleaseBuilds.Sha256FromDigest(asset.Digest);
            if (expected == null) return ("Size matches (GitHub gave no checksum)", actual);
            if (actual != expected)
                throw new InvalidDataException("The download doesn't match GitHub's SHA-256 checksum, so it wasn't kept. Try again.");
            return ("SHA-256 matches", actual);
        }

        /// <summary>
        /// Unpacks the zip and returns the folder in it that holds the exe. A full zip must be the build that was
        /// picked (its ONNX Runtime files say which).
        /// </summary>
        public static Task<string> UnpackAsync(string zipPath, string extractPath, BuildDownload download) =>
            Task.Run(() => Unpack(zipPath, extractPath, download));

        /// <inheritdoc cref="UnpackAsync"/>
        public static string Unpack(string zipPath, string extractPath, BuildDownload download)
        {
            if (Directory.Exists(extractPath)) Directory.Delete(extractPath, true);
            ZipFile.ExtractToDirectory(zipPath, extractPath, true);

            string exeName = Path.GetFileName(Environment.ProcessPath) ?? "WhaleCumOrganizer.exe";
            // Release zips keep everything inside one folder (e.g. Whales-v2.6.3-Debug-x64\)
            string? exe = Directory.GetFiles(extractPath, exeName, SearchOption.AllDirectories).FirstOrDefault();
            if (exe == null) throw new InvalidDataException($"The download doesn't contain {exeName}.");
            string sourceDir = Path.GetDirectoryName(exe)!;

            if (!download.AppOnly)
            {
                string? inZip = ReleaseBuilds.BuildInFolder(sourceDir);
                if (inZip != download.Build)
                    throw new InvalidDataException($"The download should be the {download.Build} build, but " +
                                                   (inZip == null ? "it has no ONNX Runtime files." : $"it's the {inZip} build."));
            }
            return sourceDir;
        }

        /// <summary>Free space on the drive of a folder, or long.MaxValue when it can't be read.</summary>
        internal static long FreeSpace(string folder)
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace; }
            catch { return long.MaxValue; }
        }

        /// <summary>Deletes the downloaded zip and the unpacked folder (best effort).</summary>
        internal static void CleanTemp()
        {
            try { File.Delete(ZipPath); } catch { }
            try { if (Directory.Exists(ExtractPath)) Directory.Delete(ExtractPath, true); } catch { }
        }

        /// <summary>
        /// Starts a script that waits for Whales to close, copies the new files over the app folder, deletes the old
        /// build's leftover ONNX Runtime files (only after the copy worked, when switching builds) and starts Whales
        /// again; then closes Whales.
        /// </summary>
        /// <remarks>
        /// cmd reads a .bat file in the console's OEM code page, so the script itself is ASCII only and every path
        /// goes in as an argument (%1..%5), which cmd gets as Unicode: folders like C:\Users\José work.
        /// </remarks>
        public static void InstallAndRestart(string sourceDir, IReadOnlyList<string> staleFiles) =>
            InstallAndRestart(sourceDir, staleFiles, ZipPath, ExtractPath);

        /// <summary>The same, for files somewhere else: the script deletes <paramref name="zipPath"/> and <paramref name="extractPath"/> when it's done.</summary>
        public static void InstallAndRestart(string sourceDir, IReadOnlyList<string> staleFiles, string zipPath, string extractPath)
        {
            StartInstallScript(sourceDir, staleFiles, zipPath, extractPath, restart: true);

            // Close normally so settings are saved; the script waits for the process to exit.
            Application.Current.Dispatcher.Invoke(() => Application.Current.Shutdown());
        }

        /// <summary>True once an install script was started: it's waiting for this Whales to close, so nothing may start another.</summary>
        internal static bool InstallScriptStarted { get; private set; }

        /// <summary>The install script's process (cmd), as it was started.</summary>
        internal readonly record struct ScriptProcess(int ProcessId, DateTime StartedUtc);

        /// <summary>
        /// Writes update.bat into the app folder and starts it; it waits for this process to exit before copying.
        /// <paramref name="restart"/>: start Whales again when it's done (false when installing as Whales closes).
        /// <paramref name="staged"/>: the files are an update kept for later, and <paramref name="extractPath"/> is
        /// its stage folder (see <see cref="StagedScriptLines"/>). Doesn't close Whales. Returns the script's process
        /// when it can be read.
        /// </summary>
        public static ScriptProcess? StartInstallScript(string sourceDir, IReadOnlyList<string> staleFiles, string zipPath, string extractPath, bool restart,
            bool staged = false)
        {
            if (InstallScriptStarted) throw new InvalidOperationException("An update is already being installed.");
            string mainAppPath = Environment.ProcessPath ?? throw new InvalidOperationException("Couldn't find the running exe.");
            string mainAppDir = Path.GetDirectoryName(mainAppPath) ?? throw new InvalidOperationException("Couldn't find the app folder.");
            string script = Path.Combine(mainAppDir, "update.bat");

            File.WriteAllLines(script, InstallScriptLines(staleFiles, restart, staged), System.Text.Encoding.ASCII);

            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = script,
                Arguments = InstallScriptArguments(mainAppDir, mainAppPath, sourceDir, zipPath, extractPath, Environment.ProcessId),
                WorkingDirectory = mainAppDir,
                UseShellExecute = true
            });
            InstallScriptStarted = true;
            return Describe(process);
        }

        private static ScriptProcess? Describe(Process? process)
        {
            if (process == null) return null;
            try
            {
                DateTime started;
                try { started = process.StartTime.ToUniversalTime(); }
                catch { started = DateTime.UtcNow; }   // it already ended
                return new ScriptProcess(process.Id, started);
            }
            catch
            {
                return null;
            }
        }

        internal static List<string> InstallScriptLines(IReadOnlyList<string> staleFiles, bool restart, bool staged = false)
        {
            // Stale names come from the two builds' own file lists; anything not plainly ASCII is skipped, not written
            var deletes = staleFiles.Where(f => f.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '\\')).ToList();
            if (staged) return StagedScriptLines(deletes, restart);
            const string startWhales = "start \"\" /D \"%~1\" \"%~2\"";

            var lines = new List<string>
            {
                "@echo off",
                "rem Whales updater: %1 app folder, %2 exe, %3 new files, %4 downloaded zip, %5 unpacked folder, %6 Whales' process id",
                "echo Updating Whales, please wait...",
                "set /a tries=0",
                ":wait",
                "tasklist /FI \"PID eq %~6\" 2>nul | find \"%~6\" >nul",
                "if not errorlevel 1 if %tries% lss 30 (set /a tries+=1 & timeout /t 1 /nobreak >nul & goto wait)",
                "timeout /t 1 /nobreak >nul",
                "xcopy \"%~3\" \"%~1\" /E /Y /I /Q >nul",
                "if errorlevel 1 goto failed",
            };
            lines.AddRange(deletes.Select(f => $"del /f /q \"%~1\\{f}\" >nul 2>&1"));
            if (restart) lines.Add(startWhales);
            lines.AddRange(new[]
            {
                "del /f /q \"%~4\" >nul 2>&1",
                "rd /s /q \"%~5\" >nul 2>&1",
                "(goto) 2>nul & del /f /q \"%~f0\"",
                ":failed",
                "echo.",
                "echo The update couldn't copy all of its files (xcopy exit code %errorlevel%), so some may still be the old ones.",
                "echo To fix it, download the full zip from GitHub and extract it over the Whales folder.",
                "pause",
                "del /f /q \"%~4\" >nul 2>&1",
                "rd /s /q \"%~5\" >nul 2>&1",
            });
            if (restart) lines.Add(startWhales);
            lines.Add("(goto) 2>nul & del /f /q \"%~f0\"");
            return lines;
        }

        /// <summary>
        /// The script for an update kept for later (%5 is its stage folder). Unlike the one for an update straight
        /// away, it tries xcopy again for a while when it fails (a Whales opened meanwhile holds its files until it
        /// sees the install and closes, see StagedUpdateInstaller.InstallAtStartAsync), and it starts Whales only
        /// after the stage folder is gone, so that Whales doesn't find the install still under way. Without
        /// <paramref name="restart"/> it starts Whales only when a Whales opened meanwhile asked for it ("%~5.start").
        /// </summary>
        private static List<string> StagedScriptLines(List<string> deletes, bool restart)
        {
            string startWhales = restart
                ? "del /f /q \"%~5.start\" >nul 2>&1 & start \"\" /D \"%~1\" \"%~2\""
                : "if exist \"%~5.start\" (del /f /q \"%~5.start\" >nul 2>&1 & start \"\" /D \"%~1\" \"%~2\")";

            var lines = new List<string>
            {
                "@echo off",
                "rem Whales updater: %1 app folder, %2 exe, %3 new files, %4 downloaded zip, %5 kept update's folder, %6 Whales' process id",
                "echo Updating Whales, please wait...",
                "set /a tries=0",
                ":wait",
                "tasklist /FI \"PID eq %~6\" 2>nul | find \"%~6\" >nul",
                "if not errorlevel 1 if %tries% lss 30 (set /a tries+=1 & timeout /t 1 /nobreak >nul & goto wait)",
                "timeout /t 1 /nobreak >nul",
                "set /a copies=0",
                ":copy",
                "xcopy \"%~3\" \"%~1\" /E /Y /I /Q >nul",
                "if not errorlevel 1 goto copied",
                "if %copies% lss 5 (set /a copies+=1 & timeout /t 2 /nobreak >nul & goto copy)",
                "goto failed",
                ":copied",
            };
            lines.AddRange(deletes.Select(f => $"del /f /q \"%~1\\{f}\" >nul 2>&1"));
            lines.AddRange(new[]
            {
                "del /f /q \"%~4\" >nul 2>&1",
                "rd /s /q \"%~5\" >nul 2>&1",
                startWhales,
                "(goto) 2>nul & del /f /q \"%~f0\"",
                ":failed",
                "echo.",
                "echo The update couldn't copy all of its files (xcopy exit code %errorlevel%), so some may still be the old ones.",
                "echo To fix it, download the full zip from GitHub and extract it over the Whales folder.",
                "pause",
                "del /f /q \"%~4\" >nul 2>&1",
                "rd /s /q \"%~5\" >nul 2>&1",
                startWhales,
                "(goto) 2>nul & del /f /q \"%~f0\"",
            });
            return lines;
        }

        internal static string InstallScriptArguments(string appDir, string exePath, string sourceDir, string zipPath, string extractPath, int processId)
        {
            string Quote(string path) => "\"" + path + "\"";
            return string.Join(" ", Quote(appDir), Quote(exePath), Quote(sourceDir), Quote(zipPath), Quote(extractPath), processId.ToString());
        }

        public void Dispose()
        {
            client.Dispose();
        }
    }
}
