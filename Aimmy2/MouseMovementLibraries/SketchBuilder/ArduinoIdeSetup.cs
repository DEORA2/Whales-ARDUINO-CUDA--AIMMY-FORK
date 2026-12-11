using Other;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Whales2.Other;

namespace Whales2.MouseMovementLibraries.SketchBuilder
{
    /// <summary>
    /// Sets up the full Arduino IDE when no Arduino software is on the PC: asks Arduino's GitHub for the latest IDE
    /// release, downloads its Windows zip, checks it against GitHub's SHA-256 for that file, unpacks it into
    /// %LOCALAPPDATA%\Programs\Arduino IDE (where Arduino's own installer puts a per-user install; or
    /// WHALES_ARDUINO_IDE_DIR) and adds an "Arduino IDE" shortcut to the Start menu. No installer and no admin rights.
    /// Whales then compiles and uploads with the arduino-cli inside the IDE, and the boards and libraries go where the
    /// IDE keeps them (%LOCALAPPDATA%\Arduino15, Documents\Arduino).
    /// </summary>
    internal static class ArduinoIdeSetup
    {
        /// <summary>An Arduino IDE release: its version and its Windows zip.</summary>
        public sealed record IdeRelease(string Version, ReleaseAsset Zip);

        // When GitHub can't be asked for the latest release: Arduino IDE 2.3.11 (released 12 Nov 2026), with GitHub's
        // SHA-256 for the file (https://github.com/arduino/arduino-ide/releases/tag/2.3.11)
        public static readonly IdeRelease Fallback = new("2.3.11", new ReleaseAsset(
            "arduino-ide_2.3.11_Windows_64bit.zip",
            "https://github.com/arduino/arduino-ide/releases/download/2.3.11/arduino-ide_2.3.11_Windows_64bit.zip",
            208049500,
            "sha256:c52f6bb6ae8ca511875d28b76d552c835a2f8c4dc0ef823614e0a107021a0544"));

        private const string ReleasesApi = "https://api.github.com/repos/arduino/arduino-ide/releases/latest";
        private const string DownloadPrefix = "https://github.com/arduino/arduino-ide/releases/download/";

        private static string WhalesDataDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Whales");

        private static string DefaultInstallDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Arduino IDE");

        private static string? CustomInstallDir =>
            Environment.GetEnvironmentVariable("WHALES_ARDUINO_IDE_DIR") is { Length: > 0 } custom
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(custom)) : null;

        public static string InstallDir => CustomInstallDir ?? DefaultInstallDir;

        /// <summary>The Arduino IDE's own program.</summary>
        public static string IdeExe => Path.Combine(InstallDir, "Arduino IDE.exe");

        /// <summary>The arduino-cli inside the IDE, which Whales compiles and uploads with.</summary>
        public static string CliPath => CliIn(InstallDir);

        internal static string CliIn(string ideDir) => Path.Combine(ideDir, "resources", "app", "lib", "backend", "resources", "arduino-cli.exe");

        public static bool IsInstalled => File.Exists(CliPath);

        private static string ShortcutPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Arduino IDE.lnk");

        /// <summary>The Start menu has an "Arduino IDE" shortcut (Whales' or the installer's).</summary>
        public static bool HasShortcut => File.Exists(ShortcutPath);

        /// <summary>The latest Arduino IDE release whose Windows zip GitHub has a SHA-256 for, or <see cref="Fallback"/>
        /// when GitHub can't be asked (offline, rate limit) or the release isn't usable.</summary>
        public static async Task<IdeRelease> LatestAsync(CancellationToken token)
        {
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                client.DefaultRequestHeaders.Add("User-Agent", "Whales2");
                client.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
                using var response = await client.GetAsync(ReleasesApi, token);
                if (!response.IsSuccessStatusCode) return Fallback;
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                return Parse(json.RootElement) ?? Fallback;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return Fallback;
            }
        }

        /// <summary>
        /// The Windows zip of a release from GitHub's releases API, or null when it isn't one to install: a pre-release,
        /// older than <see cref="Fallback"/>, no "arduino-ide_{version}_Windows_64bit.zip", not one of Arduino's own
        /// release downloads, or no SHA-256 to check it against.
        /// </summary>
        internal static IdeRelease? Parse(JsonElement release)
        {
            static string Text(JsonElement e, string name) =>
                e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

            if (release.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True) return null;
            if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) return null;
            string version = Text(release, "tag_name").TrimStart('v', 'V');
            if (!Version.TryParse(version, out var parsed) || parsed < Version.Parse(Fallback.Version)) return null;
            if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;

            string wanted = $"arduino-ide_{version}_Windows_64bit.zip";
            foreach (var asset in assets.EnumerateArray())
            {
                if (!Text(asset, "name").Equals(wanted, StringComparison.OrdinalIgnoreCase)) continue;
                string url = Text(asset, "browser_download_url");
                string digest = Text(asset, "digest");
                long size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var bytes) ? bytes : 0;
                if (size <= 0 || !url.StartsWith(DownloadPrefix, StringComparison.OrdinalIgnoreCase) ||
                    !Regex.IsMatch(digest, "^sha256:[0-9a-fA-F]{64}$"))
                    return null;
                return new IdeRelease(version, new ReleaseAsset(wanted, url, size, digest.ToLowerInvariant()));
            }
            return null;
        }

        /// <summary>Downloads, checks and unpacks the Arduino IDE, then adds the Start menu shortcut. Throws on failure
        /// (the message says what went wrong).</summary>
        /// <param name="step">"download", "verify", "unpack" or "shortcut" as each step starts.</param>
        /// <param name="unpacked">How far the unpacking is, 0 to 1.</param>
        public static async Task InstallAsync(IdeRelease release, IProgress<DownloadProgress> download, Action<string> step,
            IProgress<double> unpacked, CancellationToken token)
        {
            string target = InstallDir;
            if (Path.GetDirectoryName(target) == null)
                throw new IOException($"Whales won't put the Arduino IDE at the root of a drive ({target}): point WHALES_ARDUINO_IDE_DIR at a folder.");
            Directory.CreateDirectory(WhalesDataDir);
            CheckFreeSpace(release.Zip.Size, target);

            string zipPath = Path.Combine(WhalesDataDir, release.Zip.Name + ".download");
            string staging = Path.Combine(WhalesDataDir, "arduino-ide.partial");
            try
            {
                step("download");
                using (var updateManager = new UpdateManager())
                    await updateManager.DownloadAsync(release.Zip, zipPath, download, token);

                step("verify");
                await UpdateManager.VerifyAsync(release.Zip, zipPath, token);

                // Unpack into Whales' own staging folder, then move it into place in one go: a half-finished setup never
                // looks installed. A folder that's already there is never deleted (it may hold other files).
                step("unpack");
                await Task.Run(() =>
                {
                    if (Directory.Exists(staging)) Directory.Delete(staging, true);
                    Extract(zipPath, staging, unpacked, token);
                    string root = FindIdeRoot(staging)
                        ?? throw new InvalidDataException("The download doesn't contain the Arduino IDE (Arduino IDE.exe and its arduino-cli).");
                    MoveIntoPlace(root, target, token);
                }, token);

                // A shortcut like the installer's, so it's a normal Arduino IDE to the user (not for a custom test folder)
                step("shortcut");
                if (CustomInstallDir == null) CreateShortcut(ShortcutPath, Path.Combine(target, "Arduino IDE.exe"));
            }
            finally
            {
                try { File.Delete(zipPath); } catch { }
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
            }
        }

        /// <summary>The download, the unpacked IDE and its boards need room: about five times the zip (2.3.11: 198 MB zip,
        /// 531 MB unpacked, then about 400 MB of boards and libraries).</summary>
        private static void CheckFreeSpace(long zipSize, string target)
        {
            try
            {
                string? root = Path.GetPathRoot(Path.GetFullPath(target));
                if (root == null) return;
                long free = new DriveInfo(root).AvailableFreeSpace, needed = zipSize * 5;
                if (free < needed)
                    throw new IOException($"Not enough free space on {root.TrimEnd('\\')}: {UpdateManager.FormatSize(free)} free, the Arduino IDE needs about " +
                                          $"{UpdateManager.FormatSize(needed)}. Free some space, then try again.");
            }
            catch (IOException) { throw; }
            catch { }   // a drive Windows can't tell about: let the setup try
        }

        /// <summary>Unpacks the zip entry by entry (with progress), never outside the staging folder.</summary>
        private static void Extract(string zipPath, string staging, IProgress<double> unpacked, CancellationToken token)
        {
            string root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
            using var archive = ZipFile.OpenRead(zipPath);
            int total = archive.Entries.Count, done = 0;
            foreach (var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                string path = Path.GetFullPath(Path.Combine(staging, entry.FullName));
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The download has a file that points outside its folder ({entry.FullName}).");
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                    Directory.CreateDirectory(path);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    entry.ExtractToFile(path, overwrite: true);
                }
                if (++done % 100 == 0 || done == total) unpacked.Report((double)done / total);
            }
        }

        /// <summary>The folder holding "Arduino IDE.exe" and its arduino-cli: the zip's top level or one folder down.</summary>
        internal static string? FindIdeRoot(string staging)
        {
            foreach (var dir in new[] { staging }.Concat(Directory.GetDirectories(staging)))
                if (File.Exists(Path.Combine(dir, "Arduino IDE.exe")) && File.Exists(CliIn(dir)))
                    return dir;
            return null;
        }

        /// <summary>Moves the unpacked IDE to its folder: in one go when the folder isn't there yet, else file by file with
        /// the arduino-cli last (so it only looks installed once everything is there). Retries for a few seconds while
        /// antivirus scans the new files.</summary>
        private static void MoveIntoPlace(string from, string target, CancellationToken token)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (!Directory.Exists(target))
            {
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    try
                    {
                        Directory.Move(from, target);
                        return;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        if (Directory.Exists(target)) break;   // something made it meanwhile: go file by file
                        Thread.Sleep(500);
                    }
                }
            }

            string cli = CliIn(from);
            var files = Directory.GetFiles(from, "*", SearchOption.AllDirectories)
                .OrderBy(f => f.Equals(cli, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                string to = Path.Combine(target, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                MoveWithRetry(file, to);
            }
        }

        private static void MoveWithRetry(string from, string to)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(from, to, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(500);
                }
            }
        }

        /// <summary>A Start menu shortcut to the IDE, unless one is there already. Not being able to make it isn't a
        /// failure: the IDE works without it.</summary>
        private static void CreateShortcut(string link, string target)
        {
            if (File.Exists(link)) return;
            object? shell = null, shortcut = null;
            try
            {
                var type = Type.GetTypeFromProgID("WScript.Shell");
                if (type == null) return;
                shell = Activator.CreateInstance(type);
                dynamic s = shell!;
                shortcut = s.CreateShortcut(link);
                dynamic l = shortcut!;
                l.TargetPath = target;
                l.WorkingDirectory = Path.GetDirectoryName(target);
                l.IconLocation = target + ",0";
                l.Description = "Arduino IDE";
                l.Save();
            }
            catch (Exception ex)
            {
                LogManager.Log(LogManager.LogLevel.Warning, $"Couldn't add the Arduino IDE to the Start menu: {ex.Message}");
            }
            finally
            {
                if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
                if (shell != null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
            }
        }
    }
}
