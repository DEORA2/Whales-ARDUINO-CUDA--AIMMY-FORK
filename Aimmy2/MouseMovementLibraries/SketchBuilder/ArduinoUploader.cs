using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Whales2.MouseMovementLibraries.SketchBuilder
{
    /// <summary>
    /// Saves sketches under %LOCALAPPDATA%\Whales\sketches and compiles / uploads them with the Arduino IDE's
    /// command line (Arduino IDE 1.x arduino_debug.exe, or arduino-cli if it's on the PATH or next to IDE 2.x).
    /// </summary>
    internal static class ArduinoUploader
    {
        public const string Fqbn = "arduino:avr:leonardo";

        public static string SketchRoot =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Whales", "sketches");

        /// <summary>Writes the sketch to its own folder (the Arduino tools need folder name == file name). Returns the .ino path.</summary>
        public static string Save(string name, string code)
        {
            string dir = Path.Combine(SketchRoot, name);
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, name + ".ino");
            File.WriteAllText(path, code, new UTF8Encoding(false));
            return path;
        }

        private enum Tool { None, Ide1, Cli }

        private static (Tool tool, string? path) FindTool()
        {
            string? pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
            string? pf = Environment.GetEnvironmentVariable("ProgramFiles");
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            // arduino-cli: on the PATH, or bundled inside Arduino IDE 2.x
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                try
                {
                    string cli = Path.Combine(dir.Trim(), "arduino-cli.exe");
                    if (File.Exists(cli)) return (Tool.Cli, cli);
                }
                catch { }
            }
            foreach (var root in new[] { Path.Combine(local, "Programs", "Arduino IDE"), pf == null ? null : Path.Combine(pf, "Arduino IDE") })
            {
                if (root == null) continue;
                string cli = Path.Combine(root, "resources", "app", "lib", "backend", "resources", "arduino-cli.exe");
                if (File.Exists(cli)) return (Tool.Cli, cli);
            }

            // Arduino IDE 1.x
            foreach (var root in new[] { pf86, pf })
            {
                if (root == null) continue;
                string ide = Path.Combine(root, "Arduino", "arduino_debug.exe");
                if (File.Exists(ide)) return (Tool.Ide1, ide);
            }

            // Last: the arduino-cli Whales set up itself (an Arduino IDE installed later is preferred)
            if (File.Exists(ArduinoCliSetup.ExePath)) return (Tool.Cli, ArduinoCliSetup.ExePath);
            return (Tool.None, null);
        }

        public static bool IsAvailable => FindTool().tool != Tool.None;

        /// <summary>
        /// The COM port Windows lists as an Arduino (Arduino's USB vendor ids, or "Arduino" / "Leonardo" in its name), or
        /// null. Used to pick the board's port when none was chosen yet.
        /// </summary>
        public static string? FindArduinoPort()
        {
            // Asked again and again while a board resets after an upload: answer from a short cache
            if (DateTime.UtcNow - _arduinoPortAt < TimeSpan.FromSeconds(3)) return _arduinoPort;
            _arduinoPort = QueryArduinoPort();
            _arduinoPortAt = DateTime.UtcNow;
            return _arduinoPort;
        }

        private static string? _arduinoPort;
        private static DateTime _arduinoPortAt = DateTime.MinValue;

        private static string? QueryArduinoPort()
        {
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE Name LIKE '%(COM%'");
                // A slow or broken WMI must not freeze the window
                searcher.Options = new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(2), ReturnImmediately = true, Rewindable = false };
                foreach (var device in searcher.Get())
                {
                    using (device)
                    {
                        string name = device["Name"]?.ToString() ?? "", id = device["PNPDeviceID"]?.ToString() ?? "";
                        bool arduino = id.Contains("VID_2341", StringComparison.OrdinalIgnoreCase) || id.Contains("VID_2A03", StringComparison.OrdinalIgnoreCase) ||
                                       name.Contains("Arduino", StringComparison.OrdinalIgnoreCase) || name.Contains("Leonardo", StringComparison.OrdinalIgnoreCase);
                        var port = Regex.Match(name, @"\((COM\d+)\)");
                        if (arduino && port.Success) return port.Groups[1].Value;
                    }
                }
            }
            catch { }
            return null;
        }

        /// <param name="TimedOut">The tool ran past its time limit and was stopped.</param>
        /// <param name="Cancelled">The user stopped it (only installs and compile-only runs can be stopped, never an upload).</param>
        public sealed record Outcome(bool Success, string Output, bool TimedOut = false, bool Cancelled = false);

        /// <summary>Compiles the sketch for the Leonardo; with a port, also uploads it.</summary>
        public static Task<Outcome> RunAsync(string inoPath, string? uploadPort) => RunAsync(inoPath, uploadPort, Fqbn, null);

        /// <summary>Compiles the sketch for a board; with a port, also uploads it. buildDir keeps the build output
        /// (e.g. the RP2350's .uf2) in a known folder.</summary>
        public static Task<Outcome> RunAsync(string inoPath, string? uploadPort, string fqbn, string? buildDir)
        {
            var (tool, exe) = FindTool();
            if (tool == Tool.None || exe == null)
                return Task.FromResult(new Outcome(false, "No Arduino IDE found. Install the Arduino IDE, or save the sketch and upload it yourself."));

            string build = buildDir == null ? "" : tool == Tool.Ide1 ? $"--pref build.path=\"{buildDir}\" " : $"--output-dir \"{buildDir}\" ";
            string args = tool == Tool.Ide1
                ? (uploadPort == null
                    ? $"--verify --board {fqbn} {build}\"{inoPath}\""
                    : $"--upload --board {fqbn} --port {uploadPort} {build}\"{inoPath}\"")
                : (uploadPort == null
                    ? $"compile --fqbn {fqbn} {build}\"{Path.GetDirectoryName(inoPath)}\""
                    : $"compile --upload --fqbn {fqbn} --port {uploadPort} {build}\"{Path.GetDirectoryName(inoPath)}\"");
            return RunToolAsync(exe, args, TimeSpan.FromMinutes(4));
        }

        /// <summary>
        /// Libraries the Whales sketches use, with their name in the Arduino Library Manager. They aren't part of the
        /// Arduino IDE, so a fresh install doesn't have them ("fatal error: Usb.h: No such file or directory").
        /// <c>Marker</c> is a header only that library has, so another library with a Usb.h (Arduino's USBHost) doesn't
        /// count; <c>Headers</c> are the ones a sketch or a compile error can mention.
        /// </summary>
        private sealed record KnownLibrary(string Library, string Marker, string[] Headers);

        private static readonly KnownLibrary[] KnownLibraries =
        {
            new("USB Host Shield Library 2.0", "hiduniversal.h", new[] { "Usb.h", "usbhub.h", "hiduniversal.h", "hidboot.h" }),
            new("HID-Project", "HID-Project.h", new[] { "HID-Project.h", "HID-Settings.h" }),
        };

        // Installed (or found already there) this session, so later uploads don't ask the tools again
        private static readonly HashSet<string> Ready = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Compiles a sketch (and with a port, uploads it), first installing what it needs that's missing: its
        /// libraries, and for arduino-cli the Arduino AVR boards. If the compile still fails on a missing header or
        /// boards package Whales knows, that's installed and the compile runs again (a few times at most).
        /// </summary>
        /// <param name="progress">Short status lines for the window, e.g. "Installing the HID-Project library…".</param>
        /// <param name="token">Stops installs and compile-only runs. An upload, once started, always finishes.</param>
        public static async Task<Outcome> CompileAsync(string inoPath, string code, string? uploadPort, Action<string> progress,
                                                       CancellationToken token = default)
        {
            var (tool, exe) = FindTool();
            if (tool == Tool.None || exe == null)
                return new Outcome(false, "No Arduino IDE found. Install the Arduino IDE, or save the sketch and upload it yourself.");

            var prepared = await PrepareAsync(tool, exe, code, progress, token);
            if (!prepared.Success) return prepared;

            const int MaxFixes = 3;
            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // installed during this call
            for (int attempt = 0; ; attempt++)
            {
                if (token.IsCancellationRequested) return new Outcome(false, "Stopped.", Cancelled: true);
                progress(attempt == 0
                    ? (uploadPort == null ? "Compiling…" : $"Compiling and uploading to {uploadPort}… (this takes up to a minute)")
                    : (uploadPort == null ? "Compiling again…" : $"Compiling and uploading to {uploadPort} again…"));
                var outcome = await RunCompileAsync(tool, exe, inoPath, uploadPort, uploadPort == null ? token : CancellationToken.None);
                if (outcome.Success || outcome.Cancelled || attempt == MaxFixes) return outcome;

                // Something the detection missed: install it and compile again
                bool fixedSomething = false;
                foreach (var library in LibrariesMissingIn(outcome.Output))
                {
                    if (!tried.Add(library)) continue;   // installed in this call and still missing: give up on it
                    Ready.Remove("lib:" + library);
                    var installed = await InstallLibraryAsync(tool, exe, library, progress, token);
                    if (!installed.Success) return installed;
                    fixedSomething = true;
                }
                if (tool == Tool.Cli && AvrCoreMissingIn(outcome.Output) && attempt == 0)
                {
                    Ready.Remove("core:arduino:avr");
                    var installed = await InstallAvrCoreAsync(exe, progress, token);
                    if (!installed.Success) return installed;
                    fixedSomething = true;
                }
                if (!fixedSomething) return outcome;
            }
        }

        private static Task<Outcome> RunCompileAsync(Tool tool, string exe, string inoPath, string? uploadPort, CancellationToken token)
        {
            string args = tool == Tool.Ide1
                ? (uploadPort == null ? $"--verify --board {Fqbn} \"{inoPath}\"" : $"--upload --board {Fqbn} --port {uploadPort} \"{inoPath}\"")
                : (uploadPort == null ? $"compile --fqbn {Fqbn} \"{Path.GetDirectoryName(inoPath)}\"" : $"compile --upload --fqbn {Fqbn} --port {uploadPort} \"{Path.GetDirectoryName(inoPath)}\"");
            return RunToolAsync(exe, args, TimeSpan.FromMinutes(4), token);
        }

        /// <summary>
        /// Installs what every Whales sketch needs and isn't there yet: for arduino-cli the Arduino AVR boards, and the
        /// USB Host Shield 2.0 and HID-Project libraries. Used right after Whales sets up arduino-cli.
        /// </summary>
        public static async Task<Outcome> PrepareForWhalesSketchesAsync(Action<string> progress, CancellationToken token)
        {
            var (tool, exe) = FindTool();
            if (tool == Tool.None || exe == null) return new Outcome(false, "No Arduino tools found.");
            return await PrepareAsync(tool, exe, SketchTemplates.ReportLogger + "\n" + SketchTemplates.Basic(rawHid: false), progress, token);
        }

        /// <summary>Known libraries whose header a failed compile couldn't find ("fatal error: Usb.h: No such file or directory").</summary>
        internal static List<string> LibrariesMissingIn(string compileOutput) =>
            Regex.Matches(compileOutput, @"fatal error:\s*([\w.\-]+\.h):\s*No such file or directory", RegexOptions.IgnoreCase)
                 .Select(m => KnownLibraries.FirstOrDefault(k => k.Headers.Contains(m.Groups[1].Value, StringComparer.OrdinalIgnoreCase))?.Library)
                 .OfType<string>().Distinct().ToList();

        /// <summary>arduino-cli couldn't compile because the Arduino AVR boards aren't installed.</summary>
        internal static bool AvrCoreMissingIn(string compileOutput) =>
            Regex.IsMatch(compileOutput, @"platform not installed|platform '?arduino:avr'? (is )?not (found|installed)", RegexOptions.IgnoreCase);

        /// <summary>Library Manager names of the libraries the sketch includes that aren't installed.</summary>
        public static List<string> MissingLibraries(string code) =>
            KnownLibraries.Where(k => k.Headers.Any(h => Includes(code, h)) && !Ready.Contains("lib:" + k.Library) && !HasHeader(k.Marker))
                          .Select(k => k.Library).ToList();

        private static bool Includes(string code, string header) =>
            Regex.IsMatch(code, @"^\s*#\s*include\s*[<""]" + Regex.Escape(header) + @"[>""]", RegexOptions.Multiline);

        /// <summary>Where the tool in use keeps boards packages.</summary>
        internal static string DataDirForTool => FindTool().tool == Tool.Cli ? CliDataDir : Arduino15Dir;

        /// <summary>Where the tool in use installs and finds libraries.</summary>
        internal static string LibrariesDirForTool => FindTool().tool == Tool.Cli ? Path.Combine(CliUserDir, "libraries") : LibrariesDir;

        /// <summary>arduino-cli's data folder (boards packages): ARDUINO_DIRECTORIES_DATA when set, else %LOCALAPPDATA%\Arduino15.</summary>
        private static string CliDataDir =>
            Environment.GetEnvironmentVariable("ARDUINO_DIRECTORIES_DATA") is { Length: > 0 } data ? data : Arduino15Dir;

        /// <summary>arduino-cli's sketchbook (its libraries folder): ARDUINO_DIRECTORIES_USER when set, else Documents\Arduino.</summary>
        private static string CliUserDir =>
            Environment.GetEnvironmentVariable("ARDUINO_DIRECTORIES_USER") is { Length: > 0 } user
                ? user : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Arduino");

        /// <summary>True when an installed library has the header, in the folders the tool in use compiles with.</summary>
        private static bool HasHeader(string header)
        {
            var (tool, exe) = FindTool();
            var dirs = tool == Tool.Cli
                ? new List<string> { Path.Combine(CliUserDir, "libraries") }
                : new List<string> { LibrariesDir, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Arduino", "libraries") };
            if (tool == Tool.Ide1 && exe != null) dirs.Add(Path.Combine(Path.GetDirectoryName(exe)!, "libraries"));
            foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (var lib in Directory.EnumerateDirectories(dir))
                        if (File.Exists(Path.Combine(lib, header)) || File.Exists(Path.Combine(lib, "src", header))) return true;
                }
                catch { }
            }
            return false;
        }

        private static async Task<Outcome> PrepareAsync(Tool tool, string exe, string code, Action<string> progress, CancellationToken token)
        {
            // IDE 1.x ships the AVR boards; arduino-cli (and IDE 2.x before its first run) may not have them
            if (tool == Tool.Cli && !Ready.Contains("core:arduino:avr"))
            {
                if (Directory.Exists(Path.Combine(CliDataDir, "packages", "arduino", "hardware", "avr")))
                    Ready.Add("core:arduino:avr");
                else
                {
                    var core = await InstallAvrCoreAsync(exe, progress, token);
                    if (!core.Success) return core;
                }
            }
            foreach (var library in MissingLibraries(code))
            {
                var installed = await InstallLibraryAsync(tool, exe, library, progress, token);
                if (!installed.Success) return installed;
            }
            return new Outcome(true, "");
        }

        private static async Task<Outcome> InstallLibraryAsync(Tool tool, string exe, string library, Action<string> progress, CancellationToken token)
        {
            progress($"Installing the {library} library (only the first time; needs the internet)…");
            var result = await RunToolAsync(exe, tool == Tool.Ide1 ? $"--install-library \"{library}\"" : $"lib install \"{library}\"", TimeSpan.FromMinutes(5), token);
            if (!result.Success && !result.TimedOut && !result.Cancelled && tool == Tool.Cli && !AlreadyInstalled(result.Output))
            {
                // A stale or missing library index: refresh it and try again
                await RunToolAsync(exe, "lib update-index", TimeSpan.FromMinutes(3), token);
                result = await RunToolAsync(exe, $"lib install \"{library}\"", TimeSpan.FromMinutes(5), token);
            }
            if (result.Cancelled) return result;
            if (!result.Success && !AlreadyInstalled(result.Output))
                return new Outcome(false, $"Couldn't install the {library} library: {LastLines(result.Output)} " +
                                          $"Install it in the Arduino IDE (Sketch → Include Library → Manage Libraries, search \"{library}\"), then try again.");
            Ready.Add("lib:" + library);
            return new Outcome(true, result.Output);
        }

        private static async Task<Outcome> InstallAvrCoreAsync(string exe, Action<string> progress, CancellationToken token)
        {
            progress("Installing the Arduino AVR boards for the Leonardo (only the first time; needs the internet)…");
            await RunToolAsync(exe, "core update-index", TimeSpan.FromMinutes(3), token);
            var result = await RunToolAsync(exe, "core install arduino:avr", TimeSpan.FromMinutes(15), token);
            if (result.Cancelled) return result;
            if (!result.Success && !AlreadyInstalled(result.Output))
                return new Outcome(false, $"Couldn't install the Arduino AVR boards: {LastLines(result.Output)} " +
                                          "Install \"Arduino AVR Boards\" in the Arduino IDE (Tools → Board → Boards Manager), then try again.");
            Ready.Add("core:arduino:avr");
            return new Outcome(true, result.Output);
        }

        private static bool AlreadyInstalled(string output) => output.Contains("already installed", StringComparison.OrdinalIgnoreCase);

        private static string LastLines(string output) =>
            string.Join(" | ", output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(2));

        /// <summary>Installs a library from the Arduino Library Manager (e.g. "Pico PIO USB").</summary>
        public static Task<Outcome> InstallLibraryAsync(string name)
        {
            var (tool, exe) = FindTool();
            if (tool == Tool.None || exe == null) return Task.FromResult(new Outcome(false, "No Arduino IDE found."));
            return RunToolAsync(exe, tool == Tool.Ide1 ? $"--install-library \"{name}\"" : $"lib install \"{name}\"", TimeSpan.FromMinutes(5));
        }

        /// <summary>Installs a boards package (e.g. "rp2040:rp2040") from a board manager URL.</summary>
        public static Task<Outcome> InstallBoardsAsync(string package, string indexUrl)
        {
            var (tool, exe) = FindTool();
            if (tool == Tool.None || exe == null) return Task.FromResult(new Outcome(false, "No Arduino IDE found."));
            string args = tool == Tool.Ide1
                ? $"--pref boardsmanager.additional.urls={MergeBoardUrls(indexUrl)} --save-prefs --install-boards {package}"
                : $"core install {package} --additional-urls {indexUrl}";
            return RunToolAsync(exe, args, TimeSpan.FromMinutes(15));
        }

        /// <summary>The Arduino IDE 1.x board manager URLs with indexUrl added, so other boards keep working.</summary>
        private static string MergeBoardUrls(string indexUrl)
        {
            var urls = new List<string>();
            try
            {
                string prefs = Path.Combine(Arduino15Dir, "preferences.txt");
                if (File.Exists(prefs))
                    foreach (var line in File.ReadAllLines(prefs))
                        if (line.StartsWith("boardsmanager.additional.urls="))
                            urls.AddRange(line["boardsmanager.additional.urls=".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
            catch { }
            if (!urls.Contains(indexUrl, StringComparer.OrdinalIgnoreCase)) urls.Add(indexUrl);
            return string.Join(",", urls);
        }

        /// <summary>Where the Arduino IDE keeps installed boards packages.</summary>
        public static string Arduino15Dir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Arduino15");

        /// <summary>The sketchbook's libraries folder (from the IDE preferences, else Documents\Arduino\libraries).</summary>
        public static string LibrariesDir
        {
            get
            {
                try
                {
                    string prefs = Path.Combine(Arduino15Dir, "preferences.txt");
                    if (File.Exists(prefs))
                        foreach (var line in File.ReadAllLines(prefs))
                            if (line.StartsWith("sketchbook.path=") && line.Length > "sketchbook.path=".Length)
                                return Path.Combine(line["sketchbook.path=".Length..].Trim(), "libraries");
                }
                catch { }
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Arduino", "libraries");
            }
        }

        private static async Task<Outcome> RunToolAsync(string exe, string args, TimeSpan timeout, CancellationToken token = default)
        {
            if (token.IsCancellationRequested) return new Outcome(false, "Stopped.", Cancelled: true);
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            try
            {
                using var process = Process.Start(psi)!;
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                var exited = process.WaitForExitAsync();
                var stopped = Task.Delay(Timeout.Infinite, token);
                var finished = await Task.WhenAny(exited, Task.Delay(timeout), stopped);
                if (finished != exited)
                {
                    try { process.Kill(true); } catch { }
                    return finished == stopped
                        ? new Outcome(false, "Stopped.", Cancelled: true)
                        : new Outcome(false, $"The Arduino tools took more than {timeout.TotalMinutes:0} minutes and were stopped.", TimedOut: true);
                }
                string output = (await stdout + "\n" + await stderr).Trim();
                return new Outcome(process.ExitCode == 0, output);
            }
            catch (Exception ex)
            {
                return new Outcome(false, $"Couldn't run the Arduino tools: {ex.Message}");
            }
        }
    }
}
