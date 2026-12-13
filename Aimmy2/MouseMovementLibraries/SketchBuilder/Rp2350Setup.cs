using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace Whales2.MouseMovementLibraries.SketchBuilder
{
    /// <summary>
    /// Builds and flashes Whales' RP2350 mouse pass-through firmware (any RP2350 board with a USB-A port, such as the
    /// Waveshare RP2350-USB-A). The real mouse plugs into the USB-A port; the firmware reads the mouse's own HID report
    /// descriptor, so nothing has to be recorded. It is controlled over the COM port ("x,y,click" lines, Whales'
    /// "Arduino" option) or Raw HID (Whales' "RP2350 (Raw HID)" option).
    ///
    /// Building uses the Arduino IDE with Earle Philhower's arduino-pico core and the "Pico PIO USB" library. Flashing
    /// and backing up go through picotool (part of that core), picking the board by its USB serial number, with the
    /// board's BOOT drive as the fallback. A board running this firmware is rebooted into BOOT mode over its COM port
    /// (the 1200-baud reset); other boards with the Raspberry Pi reset interface through "picotool reboot".
    /// </summary>
    internal static class Rp2350Setup
    {
        // 1.1: works with more mice (descriptors over 256 bytes, absolute pointers skipped, several mouse interfaces)
        public const int FirmwareMajor = 1, FirmwareMinor = 1;

        // Generic RP2350 board definition with 2 MB flash (the smallest RP2350 boards have, e.g. the Waveshare RP2350-USB-A;
        // the Pico 2 definition assumes 4 MB), 120 MHz (PIO USB needs a multiple of 12 MHz), Adafruit TinyUSB stack, no filesystem.
        // Boards with the 80-pin RP2350B add ",variantchip=RP2350B" (FqbnFor): the default build is for the RP2350A (GPIO 0-29).
        public const string Fqbn = "rp2040:rp2040:generic_rp2350:freq=120,usbstack=tinyusb,arch=arm,flash=2097152_0";
        public const string BoardsPackage = "rp2040:rp2040";
        public const string BoardsIndexUrl = "https://github.com/earlephilhower/arduino-pico/releases/download/global/package_rp2040_index.json";
        public const string PioUsbLibrary = "Pico PIO USB";

        public static string SketchName(bool rawHid) => rawHid ? "whales_rp2350_rawhid" : "whales_rp2350_com";

        #region Boards

        /// <summary>An RP2350 board with a USB-A port: where the port is wired.</summary>
        /// <param name="DpPin">GPIO of the USB-A port's D+ (D- is the next pin).</param>
        /// <param name="VbusEnPin">GPIO that switches the USB-A port's 5 V on, or -1 when the port is always powered.</param>
        /// <param name="VbusEnHigh">The level of <paramref name="VbusEnPin"/> that switches it on.</param>
        /// <param name="Rp2350B">The 80-pin RP2350B (GPIO 0-47); else the RP2350A (GPIO 0-29).</param>
        /// <param name="Tested">Whales has been tried on it.</param>
        public sealed record Rp2350Board(string Name, int DpPin, int VbusEnPin, bool VbusEnHigh, bool Rp2350B, bool Tested);

        public const string OtherBoard = "Other board";

        // Waveshare: Whales' own test. The others: arduino-pico 5.6.0 variants\<board>\pins_arduino.h (PIN_USB_HOST_DP,
        // PIN_5V_EN / PIN_5V_EN_STATE, PICO_RP2350A): cytron_motion_2350_pro, adafruit_metro_rp2350, adafruit_fruitjam
        public static readonly Rp2350Board[] Boards =
        {
            new("Waveshare RP2350-USB-A", DpPin: 12, VbusEnPin: -1, VbusEnHigh: true, Rp2350B: false, Tested: true),
            new("Cytron Motion 2350 Pro", DpPin: 24, VbusEnPin: -1, VbusEnHigh: true, Rp2350B: false, Tested: false),
            new("Adafruit Metro RP2350",  DpPin: 32, VbusEnPin: 29, VbusEnHigh: true, Rp2350B: true,  Tested: false),
            new("Adafruit Fruit Jam",     DpPin: 1,  VbusEnPin: 11, VbusEnHigh: true, Rp2350B: true,  Tested: false),
        };

        /// <summary>The Waveshare RP2350-USB-A: the tested board, and the one settings start with.</summary>
        public static Rp2350Board DefaultBoard => Boards[0];

        /// <summary>Highest D+ pin "Other board" offers: D- is the next pin, and GPIO 47 is the RP2350B's last.</summary>
        public const int MaxOtherDpPin = 46;

        /// <summary>The first GPIO only the RP2350B has.</summary>
        public const int FirstRp2350BPin = 30;

        public static Rp2350Board? FindBoard(string? name) => Boards.FirstOrDefault(b => b.Name == name);

        /// <summary>"Other board" with the D+ pin the user picked: built for the RP2350B when D- is past GPIO 29.</summary>
        public static Rp2350Board OtherBoardWith(int dpPin) =>
            new(OtherBoard, dpPin, VbusEnPin: -1, VbusEnHigh: true, Rp2350B: dpPin + 1 >= FirstRp2350BPin, Tested: false);

        public static string FqbnFor(Rp2350Board board) => board.Rp2350B ? Fqbn + ",variantchip=RP2350B" : Fqbn;

        #endregion

        /// <summary>The firmware source for the chosen control and board.</summary>
        public static string Generate(bool rawHid, Rp2350Board board)
        {
            using var stream = typeof(Rp2350Setup).Assembly.GetManifestResourceStream("Whales.Rp2350Firmware.ino")
                               ?? throw new InvalidOperationException("The RP2350 firmware template is missing from this build.");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd()
                .Replace("@@BOARD_NAME@@", $"{board.Name} ({(board.Rp2350B ? "RP2350B" : "RP2350A")})")
                .Replace("@@RAWHID@@", rawHid ? "1" : "0")
                .Replace("@@CONTROL_NAME@@", rawHid ? "Raw HID (pick \"RP2350 (Raw HID)\" in Whales)" : "COM port (pick \"Arduino\" in Whales)")
                // Invariant: some cultures (sv-SE, fi-FI, ...) write -1 with U+2212, which breaks the firmware's #if
                .Replace("@@DP_PIN@@", Num(board.DpPin))
                .Replace("@@DM_PIN@@", Num(board.DpPin + 1))
                .Replace("@@VBUS_EN_PIN@@", Num(board.VbusEnPin))
                .Replace("@@VBUS_EN_LEVEL@@", board.VbusEnHigh ? "1" : "0")
                .Replace("@@FW_MAJOR@@", Num(FirmwareMajor))
                .Replace("@@FW_MINOR@@", Num(FirmwareMinor))
                .Replace("\r\n", "\n");
        }

        private static string Num(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

        #region What's installed

        private static string CoreRoot => Path.Combine(ArduinoUploader.DataDirForTool, "packages", "rp2040");

        /// <summary>Installed arduino-pico version (the newest), or null.</summary>
        public static string? CoreVersion()
        {
            try
            {
                string dir = Path.Combine(CoreRoot, "hardware", "rp2040");
                if (!Directory.Exists(dir)) return null;
                return Directory.GetDirectories(dir).Select(Path.GetFileName)
                    .Where(n => n != null && Version.TryParse(n, out _))
                    .OrderByDescending(n => Version.Parse(n!)).FirstOrDefault();
            }
            catch { return null; }
        }

        public static bool HasPioUsbLibrary
        {
            get
            {
                try
                {
                    string libs = ArduinoUploader.LibrariesDirForTool;
                    return Directory.Exists(libs) && Directory.GetDirectories(libs)
                        .Any(d => File.Exists(Path.Combine(d, "src", "pio_usb.h")) || File.Exists(Path.Combine(d, "pio_usb.h")));
                }
                catch { return false; }
            }
        }

        private static string? Picotool()
        {
            try
            {
                string dir = Path.Combine(CoreRoot, "tools", "pqt-picotool");
                if (!Directory.Exists(dir)) return null;
                return Directory.GetFiles(dir, "picotool.exe", SearchOption.AllDirectories).FirstOrDefault();
            }
            catch { return null; }
        }

        public static bool HasPicotool => Picotool() != null;

        private static readonly object UsbIdsLock = new();
        private static string? _usbIdsFrom;
        private static DateTime _usbIdsStamp, _usbIdsCheckedAt;
        private static IReadOnlySet<int>? _usbIds;

        /// <summary>USB IDs of the RP2350 boards in the installed arduino-pico boards.txt, or null without the core. Read
        /// once (about 40 ms); which file is installed is checked again every 30 seconds at most.</summary>
        private static IReadOnlySet<int>? Rp2350UsbIds()
        {
            lock (UsbIdsLock)
            {
                if (_usbIds != null && DateTime.UtcNow - _usbIdsCheckedAt < TimeSpan.FromSeconds(30)) return _usbIds;
                try
                {
                    string? version = CoreVersion();
                    string? path = version == null ? null : Path.Combine(CoreRoot, "hardware", "rp2040", version, "boards.txt");
                    if (path == null || !File.Exists(path)) return _usbIds = null;
                    var stamp = File.GetLastWriteTimeUtc(path);
                    if (_usbIds == null || _usbIdsFrom != path || _usbIdsStamp != stamp)
                    {
                        _usbIds = Rp2350Devices.ReadRp2350Ids(path);
                        _usbIdsFrom = path;
                        _usbIdsStamp = stamp;
                    }
                    _usbIdsCheckedAt = DateTime.UtcNow;
                    return _usbIds;
                }
                catch { return _usbIds; }
            }
        }

        #endregion

        #region Build

        public sealed record BuildResult(bool Success, string Output, string? Uf2Path, string InoPath);

        public static async Task<BuildResult> BuildAsync(bool rawHid, Rp2350Board board)
        {
            string name = SketchName(rawHid);
            string ino = ArduinoUploader.Save(name, Generate(rawHid, board));
            string buildDir = Path.Combine(Path.GetDirectoryName(ino)!, "build");
            try { if (Directory.Exists(buildDir)) foreach (var f in Directory.GetFiles(buildDir, "*.uf2")) File.Delete(f); } catch { }
            Directory.CreateDirectory(buildDir);

            var outcome = await ArduinoUploader.RunAsync(ino, null, FqbnFor(board), buildDir);
            string uf2 = Path.Combine(buildDir, name + ".ino.uf2");
            bool ok = outcome.Success && File.Exists(uf2);
            return new BuildResult(ok, outcome.Output, ok ? uf2 : null, ino);
        }

        #endregion

        #region Find the board

        /// <summary>Every board plugged in now that could be an RP2350, BOOT mode first (see <see cref="Rp2350Devices"/>).
        /// Fast (a few ms) and opens nothing, but call it off the window's thread when polling.</summary>
        public static List<UsbBoard> FindBoards() => Rp2350Devices.Scan(Rp2350UsbIds());

        /// <summary>COM ports of the boards that look like Whales firmware (239A:CAFE with a COM port).</summary>
        public static List<string> FindBoardPorts() =>
            FindBoards().Where(b => b.State == Rp2350State.Whales && b.Port != null).Select(b => b.Port!).ToList();

        /// <summary>The RP2350's BOOT drive (shown while BOOT is held at power-up, or after the 1200-baud reset).</summary>
        public static DriveInfo? FindBootDrive()
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Removable || !drive.IsReady) continue;
                    string info = Path.Combine(drive.RootDirectory.FullName, "INFO_UF2.TXT");
                    if (File.Exists(info) && File.ReadAllText(info).Contains("RP2350", StringComparison.OrdinalIgnoreCase))
                        return drive;
                }
                catch { }
            }
            return null;
        }

        /// <summary>Asks the board's firmware for its status line ("WHALES RP2350 1.0 COM mouse=... layout=..."), or null.</summary>
        public static async Task<string?> QueryInfoAsync(string port)
        {
            return await Task.Run(() =>
            {
                try
                {
                    using var serial = new SerialPort(port, 115200) { DtrEnable = true, ReadTimeout = 300, WriteTimeout = 300, NewLine = "\n" };
                    serial.Open();
                    serial.DiscardInBuffer();
                    var end = DateTime.UtcNow.AddSeconds(2);
                    serial.Write("\nINFO\n");
                    while (DateTime.UtcNow < end)
                    {
                        try
                        {
                            string line = serial.ReadLine().Trim();
                            if (line.StartsWith("WHALES RP2350", StringComparison.Ordinal)) return line;
                        }
                        catch (TimeoutException) { serial.Write("INFO\n"); }
                    }
                }
                catch { }
                return null;
            });
        }

        /// <summary>Reboots a board running this firmware (or another sketch with a COM port) into BOOT mode, by opening
        /// its port at 1200 baud. Only for ports <see cref="FindBoards"/> returned: other boards (an Arduino Leonardo)
        /// jump to their own bootloader on this too.</summary>
        /// <remarks>Done with plain Win32 calls: .NET's SerialPort.Close() can block for good when the device leaves USB
        /// while the port closes, which is exactly what this does to the board (seen on the Waveshare RP2350-USB-A).</remarks>
        public static bool RebootToBoot(string port)
        {
            using var handle = CreateFile(@"\\.\" + port, GenericRead | GenericWrite, 0, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (handle.IsInvalid) return false;
            var dcb = new Dcb { DCBlength = (uint)Marshal.SizeOf<Dcb>() };
            if (GetCommState(handle, ref dcb))
            {
                dcb.BaudRate = 1200;
                dcb.Flags = (dcb.Flags & ~0x30u) | 0x10u;   // fDtrControl = DTR_CONTROL_ENABLE: DTR goes up
                SetCommState(handle, ref dcb);              // the Pico SDK's USB serial resets on 1200 baud alone
            }
            System.Threading.Thread.Sleep(100);
            EscapeCommFunction(handle, ClrDtr);             // DTR falling at 1200 baud: arduino-pico and Adafruit TinyUSB reset
            return true;   // the caller waits for the board in BOOT mode; closing the handle is fine if it's already gone
        }

        private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, OpenExisting = 3, ClrDtr = 6;

        [StructLayout(LayoutKind.Sequential)]
        private struct Dcb
        {
            public uint DCBlength, BaudRate, Flags;
            public ushort wReserved, XonLim, XoffLim;
            public byte ByteSize, Parity, StopBits;
            public sbyte XonChar, XoffChar, ErrorChar, EofChar, EvtChar;
            public ushort wReserved1;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetCommState(Microsoft.Win32.SafeHandles.SafeFileHandle handle, ref Dcb dcb);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetCommState(Microsoft.Win32.SafeHandles.SafeFileHandle handle, ref Dcb dcb);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool EscapeCommFunction(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint function);

        /// <summary>Reboots a board that has the Raspberry Pi reset interface into BOOT mode: "picotool reboot -u -f",
        /// picked by its serial number. Needs the serial; picotool only looks at Raspberry Pi devices unless given the VID.</summary>
        public static Task<ArduinoUploader.Outcome> PicotoolRebootToBootAsync(UsbBoard board)
        {
            if (!PlainSerial(board.Serial)) return Task.FromResult(new ArduinoUploader.Outcome(false, "The board has no serial number picotool can use."));
            string vid = board.Vid == Rp2350Devices.RaspberryPiVid ? "" : $" --vid {board.Vid}";
            return RunPicotoolAsync($"reboot -u -f --ser {board.Serial}{vid}", TimeSpan.FromSeconds(20));
        }

        /// <summary>Restarts a board in BOOT mode into the firmware already on it ("picotool reboot", picked by its serial
        /// number), for when the user decides not to flash after all.</summary>
        public static Task<ArduinoUploader.Outcome> RebootToApplicationAsync(string? serial) =>
            PlainSerial(serial)
                ? RunPicotoolAsync($"reboot --ser {serial}", TimeSpan.FromSeconds(20))
                : Task.FromResult(new ArduinoUploader.Outcome(false, "The board has no serial number picotool can use."));

        #endregion

        #region Back up and flash

        public static string BackupFolder =>
            Path.Combine(ArduinoUploader.SketchRoot, "rp2350_backups");

        /// <summary>Saves the whole flash of the board in BOOT mode to a .uf2 with picotool (part of the arduino-pico core).
        /// With a serial number, only that board is read.</summary>
        public static async Task<ArduinoUploader.Outcome> BackupAsync(string uf2Path, string? serial)
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(uf2Path)!); }
            catch (Exception ex) { return new ArduinoUploader.Outcome(false, ex.Message); }

            if (serial != null && !PlainSerial(serial)) return new ArduinoUploader.Outcome(false, "The board has no serial number picotool can use.");
            string select = serial == null ? "" : $"--ser {serial} ";
            var outcome = await RunPicotoolAsync($"save -a {select}\"{uf2Path}\"", TimeSpan.FromMinutes(4));
            bool saved = outcome.Success && File.Exists(uf2Path) && new FileInfo(uf2Path).Length > 0;
            return outcome with { Success = saved };
        }

        /// <summary>Writes the .uf2 to the board in BOOT mode with picotool, picked by its serial number, checks what was
        /// written, then starts it ("load -v -x"). No BOOT drive needed.</summary>
        public static Task<ArduinoUploader.Outcome> FlashWithPicotoolAsync(string uf2Path, string serial) =>
            PlainSerial(serial)
                ? RunPicotoolAsync($"load -v -x \"{uf2Path}\" -t uf2 --ser {serial}", TimeSpan.FromMinutes(2))
                : Task.FromResult(new ArduinoUploader.Outcome(false, "The board has no serial number picotool can use."));

        /// <summary>A serial number that can go on picotool's command line as it is (an RP2350's is 16 hex digits).</summary>
        private static bool PlainSerial(string? serial) =>
            !string.IsNullOrEmpty(serial) && serial.Length <= 64 && serial.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

        private static async Task<ArduinoUploader.Outcome> RunPicotoolAsync(string arguments, TimeSpan timeout)
        {
            string? picotool = Picotool();
            if (picotool == null) return new ArduinoUploader.Outcome(false, "picotool wasn't found (it comes with the RP2350 boards package).");

            var psi = new ProcessStartInfo(picotool, arguments)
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
                if (await Task.WhenAny(exited, Task.Delay(timeout)) != exited)
                {
                    try { process.Kill(true); } catch { }
                    return new ArduinoUploader.Outcome(false, $"picotool took more than {Math.Round(timeout.TotalSeconds)} seconds and was stopped.", TimedOut: true);
                }
                string output = (await stdout + "\n" + await stderr).Trim();
                return new ArduinoUploader.Outcome(process.ExitCode == 0, output);
            }
            catch (Exception ex)
            {
                return new ArduinoUploader.Outcome(false, ex.Message);
            }
        }

        /// <summary>Copies the .uf2 to the BOOT drive and waits for the board to restart (the drive goes away).</summary>
        public static async Task<ArduinoUploader.Outcome> FlashAsync(string uf2Path, DriveInfo drive)
        {
            string target = Path.Combine(drive.RootDirectory.FullName, Path.GetFileName(uf2Path));
            try
            {
                await Task.Run(() =>
                {
                    using var source = File.OpenRead(uf2Path);
                    using var dest = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
                    source.CopyTo(dest);
                    dest.Flush(true);
                });
            }
            catch (IOException) when (!drive.IsReady)
            {
                // The board can restart as the last block lands, before Windows finishes the copy
            }
            catch (Exception ex)
            {
                return new ArduinoUploader.Outcome(false, ex.Message);
            }

            var end = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < end)
            {
                if (!IsStillThere(drive)) return new ArduinoUploader.Outcome(true, "");
                await Task.Delay(250);
            }
            return new ArduinoUploader.Outcome(false, "The board didn't restart after the copy. Unplug it and plug it back in.");
        }

        private static bool IsStillThere(DriveInfo drive)
        {
            try { return drive.IsReady && File.Exists(Path.Combine(drive.RootDirectory.FullName, "INFO_UF2.TXT")); }
            catch { return false; }
        }

        #endregion
    }
}
