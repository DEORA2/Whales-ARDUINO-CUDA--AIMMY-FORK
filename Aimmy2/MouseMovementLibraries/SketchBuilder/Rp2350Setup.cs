using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Whales2.MouseMovementLibraries.SketchBuilder
{
    /// <summary>
    /// Builds and flashes Whales' RP2350 mouse pass-through firmware (an RP2350 board with a USB-A port, such as the
    /// Waveshare RP2350-USB-A). The real mouse plugs into the USB-A port; the firmware reads the mouse's own HID report
    /// descriptor, so nothing has to be recorded. It is controlled over the COM port ("x,y,click" lines, Whales'
    /// "Arduino" option) or Raw HID (Whales' "Arduino (Raw HID)" option).
    ///
    /// Building uses the Arduino IDE with Earle Philhower's arduino-pico core and the "Pico PIO USB" library. Flashing
    /// copies the .uf2 to the board's BOOT drive; a board already running this firmware is rebooted into BOOT mode
    /// over its COM port (the 1200-baud reset).
    /// </summary>
    internal static class Rp2350Setup
    {
        public const int FirmwareMajor = 1, FirmwareMinor = 0;
        public const int DefaultDpPin = 12;   // Waveshare RP2350-USB-A: D+ GPIO12, D- GPIO13

        // Pico 2 board definition, 120 MHz (PIO USB needs a multiple of 12 MHz), Adafruit TinyUSB stack, no filesystem
        public const string Fqbn = "rp2040:rp2040:rpipico2:freq=120,usbstack=tinyusb,arch=arm,flash=4194304_0";
        public const string BoardsPackage = "rp2040:rp2040";
        public const string BoardsIndexUrl = "https://github.com/earlephilhower/arduino-pico/releases/download/global/package_rp2040_index.json";
        public const string PioUsbLibrary = "Pico PIO USB";

        private const int RaspberryPiVid = 0x2E8A;

        public static string SketchName(bool rawHid) => rawHid ? "whales_rp2350_rawhid" : "whales_rp2350_com";

        /// <summary>The firmware source for the chosen control and USB-A D+ pin (D- is the next pin).</summary>
        public static string Generate(bool rawHid, int dpPin)
        {
            using var stream = typeof(Rp2350Setup).Assembly.GetManifestResourceStream("Whales.Rp2350Firmware.ino")
                               ?? throw new InvalidOperationException("The RP2350 firmware template is missing from this build.");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd()
                .Replace("@@RAWHID@@", rawHid ? "1" : "0")
                .Replace("@@CONTROL_NAME@@", rawHid ? "Raw HID (pick \"Arduino (Raw HID)\" in Whales)" : "COM port (pick \"Arduino\" in Whales)")
                .Replace("@@DP_PIN@@", dpPin.ToString())
                .Replace("@@DM_PIN@@", (dpPin + 1).ToString())
                .Replace("@@FW_MAJOR@@", FirmwareMajor.ToString())
                .Replace("@@FW_MINOR@@", FirmwareMinor.ToString())
                .Replace("\r\n", "\n");
        }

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

        #endregion

        #region Build

        public sealed record BuildResult(bool Success, string Output, string? Uf2Path, string InoPath);

        public static async Task<BuildResult> BuildAsync(bool rawHid, int dpPin)
        {
            string name = SketchName(rawHid);
            string ino = ArduinoUploader.Save(name, Generate(rawHid, dpPin));
            string buildDir = Path.Combine(Path.GetDirectoryName(ino)!, "build");
            try { if (Directory.Exists(buildDir)) foreach (var f in Directory.GetFiles(buildDir, "*.uf2")) File.Delete(f); } catch { }
            Directory.CreateDirectory(buildDir);

            var outcome = await ArduinoUploader.RunAsync(ino, null, Fqbn, buildDir);
            string uf2 = Path.Combine(buildDir, name + ".ino.uf2");
            bool ok = outcome.Success && File.Exists(uf2);
            return new BuildResult(ok, outcome.Output, ok ? uf2 : null, ino);
        }

        #endregion

        #region Find the board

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

        /// <summary>COM ports that belong to a Raspberry Pi VID board (what this firmware shows up as).</summary>
        public static List<string> FindBoardPorts()
        {
            var present = new HashSet<string>(SerialPort.GetPortNames(), StringComparer.OrdinalIgnoreCase);
            var ports = new List<string>();
            try
            {
                using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
                if (usb == null) return ports;
                string prefix = $"VID_{RaspberryPiVid:X4}&";
                foreach (var device in usb.GetSubKeyNames().Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                {
                    using var deviceKey = usb.OpenSubKey(device);
                    if (deviceKey == null) continue;
                    foreach (var instance in deviceKey.GetSubKeyNames())
                    {
                        using var parameters = deviceKey.OpenSubKey(instance + @"\Device Parameters");
                        if (parameters?.GetValue("PortName") is string port && present.Contains(port) && !ports.Contains(port))
                            ports.Add(port);
                    }
                }
            }
            catch { }
            return ports;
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

        /// <summary>Reboots a board running this firmware into BOOT mode (opening its port at 1200 baud).</summary>
        public static bool RebootToBoot(string port)
        {
            try
            {
                using var serial = new SerialPort(port, 1200) { DtrEnable = true };
                serial.Open();
                System.Threading.Thread.Sleep(100);
                serial.DtrEnable = false;
                serial.Close();
                return true;
            }
            catch (IOException) { return true; }   // the board resets while the port closes
            catch { return false; }
        }

        #endregion

        #region Back up and flash

        public static string BackupFolder =>
            Path.Combine(ArduinoUploader.SketchRoot, "rp2350_backups");

        /// <summary>Saves the whole flash of the board in BOOT mode to a .uf2 with picotool (part of the arduino-pico core).</summary>
        public static async Task<ArduinoUploader.Outcome> BackupAsync(string uf2Path)
        {
            string? picotool = Picotool();
            if (picotool == null) return new ArduinoUploader.Outcome(false, "picotool wasn't found (it comes with the RP2350 boards package).");
            Directory.CreateDirectory(Path.GetDirectoryName(uf2Path)!);

            var psi = new ProcessStartInfo(picotool, $"save -a \"{uf2Path}\"")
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
                if (await Task.WhenAny(exited, Task.Delay(TimeSpan.FromMinutes(2))) != exited)
                {
                    try { process.Kill(true); } catch { }
                    return new ArduinoUploader.Outcome(false, "picotool took more than 2 minutes and was stopped.");
                }
                string output = (await stdout + "\n" + await stderr).Trim();
                bool ok = process.ExitCode == 0 && File.Exists(uf2Path) && new FileInfo(uf2Path).Length > 0;
                return new ArduinoUploader.Outcome(ok, output);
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
