using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using Microsoft.Win32;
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
            // (Whales' own Arduino IDE setup puts it in the first of these, like Arduino's per-user installer)
            foreach (var root in new[] { ArduinoIdeSetup.InstallDir, Path.Combine(local, "Programs", "Arduino IDE"), pf == null ? null : Path.Combine(pf, "Arduino IDE") })
            {
                if (root == null) continue;
                string cli = ArduinoIdeSetup.CliIn(root);
                if (File.Exists(cli)) return (Tool.Cli, cli);
            }

            // Arduino IDE 1.x
            foreach (var root in new[] { pf86, pf })
            {
                if (root == null) continue;
                string ide = Path.Combine(root, "Arduino", "arduino_debug.exe");
                if (File.Exists(ide)) return (Tool.Ide1, ide);
            }

            // Last: the arduino-cli earlier Whales versions set up by themselves (an Arduino IDE is preferred)
            if (File.Exists(ArduinoCliSetup.ExePath)) return (Tool.Cli, ArduinoCliSetup.ExePath);
            return (Tool.None, null);
        }

        public static bool IsAvailable => FindTool().tool != Tool.None;

        /// <summary>
        /// The COM ports of Arduino Leonardo (or compatible ATmega32u4) boards that are plugged in, on whatever COM number
        /// Windows gave them. Found by USB id (every 16 MHz ATmega32u4 board in Arduino's AVR boards: Leonardo, Micro,
        /// Esplora, Yún, ...; SparkFun's 32u4 boards), or by a name like "Arduino Leonardo". With none of those, any
        /// native USB serial board (a clone with its own USB id). The port number comes from the device's own registry
        /// entry, so a board whose Windows name doesn't show "(COMx)" (a sketch can rename the board) is found too.
        /// Boards running a sketch come first, a board sitting in its bootloader last.
        /// </summary>
        public static IReadOnlyList<string> FindArduinoPorts(bool fresh = false) => Query(fresh).Arduinos;

        /// <summary>The first of <see cref="FindArduinoPorts"/>, or null.</summary>
        public static string? FindArduinoPort(bool fresh = false) => FindArduinoPorts(fresh).FirstOrDefault();

        /// <summary>The ports of boards running a sketch (not sitting in their bootloader); with no known board at all,
        /// the native USB serial boards.</summary>
        public static IReadOnlyList<string> FindBoardPorts(bool fresh = false) => Query(fresh).Boards;

        /// <summary>The first of <see cref="FindBoardPorts"/>, or null.</summary>
        public static string? FindBoardPort(bool fresh = false) => FindBoardPorts(fresh).FirstOrDefault();

        /// <summary><see cref="FindBoardPorts"/> off the calling thread: asking Windows takes 50-200 ms (longer while it
        /// sets up a new device), which polling loops shouldn't spend on the window's thread.</summary>
        public static Task<IReadOnlyList<string>> FindBoardPortsAsync(bool fresh = false) => Task.Run(() => FindBoardPorts(fresh));

        private static SortedPorts Query(bool fresh)
        {
            // Asked again and again while a board resets after an upload: answer from a short cache
            lock (PortsLock)
            {
                if (fresh || DateTime.UtcNow - _arduinoPortsAt >= TimeSpan.FromSeconds(3))
                {
                    _arduinoPorts = SortPorts(ListSerialDevices(), SerialPort.GetPortNames());
                    _arduinoPortsAt = DateTime.UtcNow;
                }
                return _arduinoPorts;
            }
        }

        private static readonly object PortsLock = new();
        private static SortedPorts _arduinoPorts = new(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
        private static DateTime _arduinoPortsAt = DateTime.MinValue;

        /// <summary>A COM port and the device behind it, as Windows lists it.</summary>
        internal readonly record struct SerialDevice(string Port, string Name, string PnpId, string Service);

        /// <summary>Ports of known ATmega32u4 boards running a sketch, the same boards in their bootloader, and other
        /// native USB serial devices (possibly a clone with its own USB id).</summary>
        internal sealed record SortedPorts(IReadOnlyList<string> Running, IReadOnlyList<string> Bootloader, IReadOnlyList<string> UsbSerial)
        {
            private bool AnyKnown => Running.Count + Bootloader.Count > 0;

            /// <summary>Known boards (running first, then in their bootloader); with none, the native USB serial devices.</summary>
            public IReadOnlyList<string> Arduinos => AnyKnown ? Running.Concat(Bootloader).ToList() : UsbSerial;

            /// <summary>Known boards running a sketch; with no known board at all, the native USB serial devices.</summary>
            public IReadOnlyList<string> Boards => AnyKnown ? Running : UsbSerial;
        }

        internal enum PortKind { Board, Bootloader, UsbSerial, Other }

        // From the vid.N / pid.N lists of the 16 MHz ATmega32u4 boards in Arduino's AVR boards (boards.txt, core 1.8.8),
        // the ones a Leonardo sketch runs on: the 0x80xx / 0x82xx ids are the board running a sketch, 0x00xx / 0x02xx the
        // same board in its bootloader.
        private static readonly HashSet<string> Board32u4 = new(StringComparer.OrdinalIgnoreCase)
        {
            "2341:8036", "2341:8037", "2341:8237", "2341:803C", "2341:8038", "2341:8039", "2341:8041",
            "2A03:8036", "2A03:8037", "2A03:803C", "2A03:8038", "2A03:8039", "2A03:8040", "2A03:8041", "2A03:8050", "2A03:8056", "2A03:8001"
        };
        private static readonly HashSet<string> Bootloader32u4 = new(StringComparer.OrdinalIgnoreCase)
        {
            "2341:0036", "2341:0037", "2341:0237", "2341:003C", "2341:0038", "2341:0039", "2341:0041",
            "2A03:0036", "2A03:0037", "2A03:003C", "2A03:0038", "2A03:0039", "2A03:0040", "2A03:0041", "2A03:0050", "2A03:0056", "2A03:0001"
        };
        // ATmega32u4 boards that run at 8 MHz (LilyPad USB, Circuit Playground in the same boards.txt): every sketch Whales
        // makes is built for the 16 MHz Leonardo, and on these the board's USB wouldn't come up after the upload
        private static readonly HashSet<string> Board32u4At8MHz = new(StringComparer.OrdinalIgnoreCase) { "1B4F:9207", "1B4F:9208", "239A:8011" };

        /// <summary>What a COM port's device is, for picking the Leonardo. Pure, so it can be checked without hardware.</summary>
        internal static PortKind Classify(SerialDevice device)
        {
            var id = Regex.Match(device.PnpId, @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase);
            string vid = id.Success ? id.Groups[1].Value.ToUpperInvariant() : "", usb = id.Success ? $"{vid}:{id.Groups[2].Value.ToUpperInvariant()}" : "";
            if (Board32u4At8MHz.Contains(usb)) return PortKind.Other;
            if (Board32u4.Contains(usb)) return PortKind.Board;
            if (Bootloader32u4.Contains(usb)) return PortKind.Bootloader;
            // SparkFun's ATmega32u4 boards (Pro Micro, Fio, ...) use more ids than Arduino's boards list
            if (vid == "1B4F") return PortKind.Board;
            // Another Arduino (Uno, Mega, ...) can't be a USB mouse: not a candidate
            if (vid is "2341" or "2A03") return PortKind.Other;
            if (Regex.IsMatch(device.Name, @"Leonardo|Arduino Micro|Pro Micro|ATmega32U4", RegexOptions.IgnoreCase)) return PortKind.Board;
            // A native USB serial port (Windows' usbser driver) on an unknown id: maybe a clone. Not a Raspberry Pi
            // RP2040 / RP2350, nor Whales' RP2350 firmware (239A:CAFE, Adafruit TinyUSB's default ids): those have their own
            // setup, and a Leonardo upload's 1200-baud reset would drop them into BOOT mode. USB-to-serial chips and
            // Bluetooth ports use other drivers.
            if (device.Service.Equals("usbser", StringComparison.OrdinalIgnoreCase) && vid != "2E8A" && usb != "239A:CAFE") return PortKind.UsbSerial;
            return PortKind.Other;
        }

        /// <summary>Sorts the devices' ports into <see cref="SortedPorts"/>, keeping only ports Windows lists as present,
        /// each once, in COM number order.</summary>
        internal static SortedPorts SortPorts(IEnumerable<SerialDevice> devices, IEnumerable<string> presentPorts)
        {
            var present = new HashSet<string>(presentPorts, StringComparer.OrdinalIgnoreCase);
            var kinds = new Dictionary<string, PortKind>(StringComparer.OrdinalIgnoreCase);
            foreach (var device in devices)
            {
                if (!present.Contains(device.Port)) continue;
                var kind = Classify(device);
                // A port can show up more than once (the interface and its parent): the most telling answer wins
                if (!kinds.TryGetValue(device.Port, out var known) || kind < known) kinds[device.Port] = kind;
            }
            List<string> Of(PortKind kind) => kinds.Where(k => k.Value == kind).Select(k => k.Key.ToUpperInvariant())
                .OrderBy(p => p.Length).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            return new SortedPorts(Of(PortKind.Board), Of(PortKind.Bootloader), Of(PortKind.UsbSerial));
        }

        /// <summary>Every device Windows lists with a COM port (or a USB serial interface whose port is in the registry).</summary>
        private static List<SerialDevice> ListSerialDevices()
        {
            var devices = new List<SerialDevice>();
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT Name, PNPDeviceID, Service FROM Win32_PnPEntity WHERE Name LIKE '%(COM%' OR Service = 'usbser' " +
                    "OR PNPDeviceID LIKE '%VID[_]2341%' OR PNPDeviceID LIKE '%VID[_]2A03%' OR PNPDeviceID LIKE '%VID[_]1B4F%' OR PNPDeviceID LIKE '%VID[_]239A%'");
                // A slow or broken WMI must not freeze the window
                searcher.Options = new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(2), ReturnImmediately = true, Rewindable = false };
                foreach (var device in searcher.Get())
                {
                    using (device)
                    {
                        string name = device["Name"]?.ToString() ?? "", id = device["PNPDeviceID"]?.ToString() ?? "", service = device["Service"]?.ToString() ?? "";
                        if (PortOf(name, id) is string port) devices.Add(new SerialDevice(port, name, id, service));
                    }
                }
            }
            catch { }
            return devices;
        }

        /// <summary>A device's COM port: from its name ("... (COM12)"), else its PortName (the serial interface of a USB board).</summary>
        private static string? PortOf(string name, string pnpId)
        {
            var match = Regex.Match(name, @"\((COM\d+)\)");
            if (match.Success) return match.Groups[1].Value;
            if (pnpId.Length == 0) return null;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{pnpId}\Device Parameters");
                return key?.GetValue("PortName") is string port && Regex.IsMatch(port, @"^COM\d+$", RegexOptions.IgnoreCase) ? port.ToUpperInvariant() : null;
            }
            catch
            {
                return null;
            }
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
            // hidcomposite.h: only in this library (not Arduino's own USBHost), and only in versions new enough for the sketches
            new("USB Host Shield Library 2.0", "hidcomposite.h", new[] { "Usb.h", "usbhub.h", "hidcomposite.h", "hiduniversal.h", "hidboot.h" }),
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
                // Started off the calling thread: the first start of a freshly unpacked tool can wait a long time while
                // Windows checks it, and the window mustn't freeze meanwhile
                using var process = await Task.Run(() => Process.Start(psi)!);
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
