using Other;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Whales2.Other;

namespace Whales2.MouseMovementLibraries.SketchBuilder
{
    /// <summary>
    /// Sets up Arduino's own command-line tool (arduino-cli) when no Arduino software is on the PC, so the sketch builder
    /// can compile and upload without the user installing the Arduino IDE. Downloads the pinned release from Arduino's
    /// GitHub, checks it against Arduino's SHA-256 and unpacks it into %LOCALAPPDATA%\Whales\arduino-cli (or
    /// WHALES_ARDUINO_DIR). Nothing is installed in Windows. The boards and libraries it then installs go where the
    /// Arduino IDE keeps them (%LOCALAPPDATA%\Arduino15, Documents\Arduino), so an IDE installed later shares them.
    /// </summary>
    internal static class ArduinoCliSetup
    {
        public const string Version = "1.6.0";

        // https://github.com/arduino/arduino-cli/releases/tag/v1.6.0. The SHA-256 is the one in Arduino's
        // 1.6.0-checksums.txt (GitHub's digest for the file is the same).
        private static readonly ReleaseAsset Zip = new(
            "arduino-cli_1.6.0_Windows_64bit.zip",
            "https://github.com/arduino/arduino-cli/releases/download/v1.6.0/arduino-cli_1.6.0_Windows_64bit.zip",
            20404890,
            "sha256:2769b9b282ce597db9679d8ec14d726d57004ca4205ef4d7a795bf36b6cdc9d8");

        public static long DownloadSize => Zip.Size;

        private static string WhalesDataDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Whales");

        public static string InstallDir =>
            Environment.GetEnvironmentVariable("WHALES_ARDUINO_DIR") is { Length: > 0 } custom
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(custom))
                : Path.Combine(WhalesDataDir, "arduino-cli");

        public static string ExePath => Path.Combine(InstallDir, "arduino-cli.exe");

        public static bool IsInstalled => File.Exists(ExePath);

        /// <summary>Downloads, checks and unpacks arduino-cli. Throws on failure (the message says what went wrong).</summary>
        /// <param name="step">"download", "verify" or "unpack" as each step starts.</param>
        public static async Task InstallAsync(IProgress<DownloadProgress> download, Action<string> step, CancellationToken token)
        {
            string target = InstallDir;
            if (Path.GetDirectoryName(target) == null)
                throw new IOException($"Whales won't put arduino-cli at the root of a drive ({target}): point WHALES_ARDUINO_DIR at a folder.");
            Directory.CreateDirectory(WhalesDataDir);
            string zipPath = Path.Combine(WhalesDataDir, Zip.Name + ".download");
            string staging = Path.Combine(WhalesDataDir, "arduino-cli.partial");
            try
            {
                step("download");
                using (var updateManager = new UpdateManager())
                    await updateManager.DownloadAsync(Zip, zipPath, download, token);

                step("verify");
                await UpdateManager.VerifyAsync(Zip, zipPath, token);

                // Unpack into Whales' own staging folder, then move the files into place, the exe last: a half-finished
                // setup never looks installed. The target folder itself is never deleted (it may hold other files).
                step("unpack");
                await Task.Run(() =>
                {
                    if (Directory.Exists(staging)) Directory.Delete(staging, true);
                    ZipFile.ExtractToDirectory(zipPath, staging);
                    if (!File.Exists(Path.Combine(staging, "arduino-cli.exe")))
                        throw new InvalidDataException("The download doesn't contain arduino-cli.exe.");
                    Directory.CreateDirectory(target);
                    foreach (var file in Directory.GetFiles(staging).OrderBy(f => f.EndsWith("arduino-cli.exe", StringComparison.OrdinalIgnoreCase)))
                        MoveWithRetry(file, Path.Combine(target, Path.GetFileName(file)));
                }, token);
            }
            finally
            {
                try { File.Delete(zipPath); } catch { }
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
            }
        }

        /// <summary>Moves a file, retrying for a few seconds while something (often antivirus scanning a new exe) holds it.</summary>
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
    }
}
