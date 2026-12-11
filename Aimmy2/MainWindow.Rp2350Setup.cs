using Whales2.Class;
using Whales2.MouseMovementLibraries.SketchBuilder;
using Whales2.UILibrary;
using Class;
using Microsoft.Win32;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using UILibrary;
using InputLogic;
using Visuality;

namespace Whales2
{
    /// <summary>
    /// RP2350 setup page (opened from the Device page): builds Whales' RP2350 pass-through firmware for COM port or
    /// Raw HID control, flashes it over the board's BOOT drive, checks which mouse it sees, and connects Whales to it.
    /// </summary>
    public partial class MainWindow
    {
        private const string Rp2350Page = "RP2350 setup";
        private const string WaveshareUsbAPin = "GPIO 12 (Waveshare)";

        private ADropdown? _rpControlDropdown, _rpPinDropdown;
        private TextBlock? _rpToolsText, _rpDriveText, _rpStatus, _rpInfoText;
        private Button? _rpFlashButton;
        private DispatcherTimer? _rpTimer;
        private bool _rpBusy;
        private string? _rpUf2;          // last build
        private string? _rpUf2Settings;  // control + pin it was built with
        private BoardAnimation? _rpBoard;
        private DateTime _rpBoardHoldUntil;   // keeps a result (done / problem) on screen for a while

        private FrameworkElement BuildRp2350SetupPage()
        {
            var root = new StackPanel { Margin = PageMargin, MaxWidth = 860 };

            var back = MakeButton("Back to Device", () => ShowPage("Device"));
            back.HorizontalAlignment = HorizontalAlignment.Left;
            back.Margin = new Thickness(4, 0, 0, 12);
            root.Children.Add(back);

            // Intro + tools
            var intro = new CardBuilder(this, "Set up your RP2350",
                "For an RP2350 board with a USB-A port, such as the Waveshare RP2350-USB-A. Your mouse plugs into the USB-A port and passes " +
                "through to the PC, and Whales adds its moves on top. The firmware reads your mouse's layout by itself: nothing to record.");
            var testing = Paragraph("In testing: this hasn't been tried on many boards and mice yet. Keep \"Back up the current firmware first\" on " +
                "so you can put your old firmware back, and report problems on GitHub.");
            testing.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x3B));
            testing.FontWeight = FontWeights.SemiBold;
            intro.AddElement(testing);
            _rpToolsText = Paragraph("");
            intro.AddElement(_rpToolsText);
            intro.AddAction("Install missing parts", "Adds the RP2350 boards package and the Pico PIO USB library to the Arduino tools",
                () => _ = InstallRp2350PartsAsync());
            root.Children.Add(intro.Root);

            // 1. Options
            var pins = new List<string>();
            for (int p = 0; p <= 27; p++) pins.Add(p == Rp2350Setup.DefaultDpPin ? WaveshareUsbAPin : $"GPIO {p}");
            var options = new CardBuilder(this, "1. Choose how Whales controls it")
                .AddDropdown("RP2350 Control", "Control over", "COM port: the \"Arduino\" device type. Raw HID: \"Arduino (Raw HID)\", no COM port needed",
                    new[] { ControlCom, ControlRawHid }, d => _rpControlDropdown = d)
                .AddDropdown("RP2350 Host Pin", "USB-A D+ pin", "The GPIO wired to the USB-A port's D+ (D- is the next pin). Leave it on GPIO 12 for the Waveshare RP2350-USB-A",
                    pins, d => _rpPinDropdown = d)
                .AddToggle("RP2350 Backup Firmware", "Back up the current firmware first",
                    "Saves what's on the board to a .uf2 before flashing, so you can put it back");
            root.Children.Add(options.Root);

            // 2. Build and flash
            var flash = new CardBuilder(this, "2. Build and flash",
                "Plug the board into the PC. If it isn't running Whales firmware yet, hold its BOOT button while plugging it in: it shows up as a drive called RP2350.");
            _rpBoard = new BoardAnimation(BoardKind.Rp2350);
            _rpBoard.SetState(BoardState.Idle, "RP2350 with a USB-A port", "Your mouse plugs into the board's USB-A port, the board plugs into your PC");
            flash.AddElement(_rpBoard);
            _rpDriveText = Paragraph("Looking for the board…");
            flash.AddElement(_rpDriveText);
            _rpFlashButton = MakeButton("Build and flash", () => _ = BuildAndFlashRp2350Async(), primary: true);
            flash.AddElement(ButtonRow(
                _rpFlashButton,
                MakeButton("Reboot to BOOT mode", RebootRp2350ToBoot),
                MakeButton("Save .uf2…", () => _ = SaveRp2350FileAsync(uf2: true)),
                MakeButton("Save .ino…", () => _ = SaveRp2350FileAsync(uf2: false))));
            _rpStatus = Paragraph("");
            flash.AddElement(_rpStatus);
            root.Children.Add(flash.Root);

            // 3. Check and use
            var use = new CardBuilder(this, "3. Check it and use it", "Plug your mouse into the board's USB-A port first");
            use.AddElement(ButtonRow(
                MakeButton("Check board", () => _ = CheckRp2350Async()),
                MakeButton("Use it in Whales", UseRp2350InWhales, primary: true)));
            _rpInfoText = Paragraph("");
            use.AddElement(_rpInfoText);
            root.Children.Add(use.Root);

            _rpTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _rpTimer.Tick += (_, _) => { if (_currentPage == Rp2350Page) RefreshRp2350Board(); };
            _rpTimer.Start();

            RefreshRp2350Tools();
            return MakeScrollPage(root);
        }

        #region RP2350 helpers

        private bool Rp2350UsesRawHid => SelectedText(_rpControlDropdown) == ControlRawHid;

        private int Rp2350DpPin
        {
            get
            {
                var m = Regex.Match(SelectedText(_rpPinDropdown) ?? "", @"\d+");
                return m.Success ? int.Parse(m.Value) : Rp2350Setup.DefaultDpPin;
            }
        }

        private string Rp2350Settings => $"{Rp2350UsesRawHid}|{Rp2350DpPin}";

        /// <summary>Sets the board picture. hold: keep it (a result) for a few seconds before the
        /// once-a-second board check may change it.</summary>
        private void SetRpBoard(BoardState state, string title, string subtitle = "", bool hold = false)
        {
            if (_rpBoard == null) return;
            _rpBoard.SetState(state, title, subtitle);
            _rpBoardHoldUntil = hold ? DateTime.UtcNow.AddSeconds(8) : DateTime.MinValue;
        }

        private void ShowRp2350Status(string text)
        {
            if (_rpStatus != null) _rpStatus.Text = text;
        }

        private (bool ide, string? core, bool pioUsb) Rp2350Tools() =>
            (ArduinoUploader.IsAvailable, Rp2350Setup.CoreVersion(), Rp2350Setup.HasPioUsbLibrary);

        private void RefreshRp2350Tools()
        {
            if (_rpToolsText == null) return;
            var (ide, core, pioUsb) = Rp2350Tools();
            if (!ide)
            {
                _rpToolsText.Text = "No Arduino tools found. Whales can set up Arduino's command-line tool for you when you build the firmware, " +
                                    "or install the Arduino IDE (1.8 or 2.x) yourself: Whales uses it to build the firmware.";
                return;
            }
            _rpToolsText.Text =
                $"Arduino tools: found · RP2350 boards: {(core != null ? core : "missing")} · Pico PIO USB library: {(pioUsb ? "found" : "missing")}" +
                (core != null && pioUsb ? "\nEverything needed is installed." : "\nPress \"Install missing parts\" (needs internet, a few minutes).");
        }

        private void RefreshRp2350Board()
        {
            if (_rpDriveText == null || _rpBusy) return;
            var drive = Rp2350Setup.FindBootDrive();
            if (drive != null)
            {
                _rpDriveText.Text = $"RP2350 in BOOT mode on drive {drive.Name.TrimEnd('\\')}: ready to flash.";
                if (DateTime.UtcNow > _rpBoardHoldUntil)
                    SetRpBoard(BoardState.WaitingBoot, $"In BOOT mode on drive {drive.Name.TrimEnd('\\')}", "Ready to flash");
                return;
            }
            var ports = Rp2350Setup.FindBoardPorts();
            _rpDriveText.Text = ports.Count > 0
                ? $"RP2350 board on {string.Join(", ", ports)}. Build and flash reboots it into BOOT mode by itself if it runs Whales firmware."
                : "No RP2350 found. Hold BOOT while plugging it in.";
            if (DateTime.UtcNow > _rpBoardHoldUntil)
            {
                if (ports.Count > 0) SetRpBoard(BoardState.Live, $"RP2350 on {string.Join(", ", ports)}", "Running Whales firmware");
                else SetRpBoard(BoardState.Idle, "No RP2350 found", "Plug it in, or hold BOOT while plugging it in to flash it");
            }
        }

        private async Task<bool> InstallRp2350PartsAsync()
        {
            var (ide, core, pioUsb) = Rp2350Tools();
            if (!ide)
            {
                ShowRp2350Status("No Arduino tools found: set them up in the window, then try again.");
                OfferArduinoTools(leonardo: false, then: null);
                return false;
            }
            if (core != null && pioUsb) { ShowRp2350Status("Nothing missing."); RefreshRp2350Tools(); return true; }

            var parts = new List<string>();
            if (core == null) parts.Add("the RP2350 boards package (arduino-pico by Earle Philhower, about 300 MB)");
            if (!pioUsb) parts.Add("the Pico PIO USB library (about 50 KB)");
            if (MessageBox.Show($"Download and install {string.Join(" and ", parts)} into the Arduino tools?",
                    Rp2350Page, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return false;

            _rpBusy = true;
            try
            {
                if (core == null)
                {
                    ShowRp2350Status("Installing the RP2350 boards package… (this takes a few minutes)");
                    SetRpBoard(BoardState.Building, "Installing the RP2350 boards package", "This takes a few minutes");
                    var r = await ArduinoUploader.InstallBoardsAsync(Rp2350Setup.BoardsPackage, Rp2350Setup.BoardsIndexUrl);
                    if (!r.Success || Rp2350Setup.CoreVersion() == null) { ShowRp2350Status("Installing the boards package failed: " + LastLines(r.Output)); SetRpBoard(BoardState.Error, "Install failed", hold: true); return false; }
                }
                if (!Rp2350Setup.HasPioUsbLibrary)
                {
                    ShowRp2350Status("Installing the Pico PIO USB library…");
                    SetRpBoard(BoardState.Building, "Installing the Pico PIO USB library");
                    var r = await ArduinoUploader.InstallLibraryAsync(Rp2350Setup.PioUsbLibrary);
                    if (!r.Success || !Rp2350Setup.HasPioUsbLibrary) { ShowRp2350Status("Installing Pico PIO USB failed: " + LastLines(r.Output)); SetRpBoard(BoardState.Error, "Install failed", hold: true); return false; }
                }
                ShowRp2350Status("Installed.");
                return true;
            }
            finally
            {
                _rpBusy = false;
                RefreshRp2350Tools();
            }
        }

        private static string LastLines(string output, int count = 3)
        {
            var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            var errors = lines.Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).Take(count).ToList();
            return string.Join(" | ", errors.Count > 0 ? errors : lines.TakeLast(count));
        }

        /// <summary>Builds the firmware for the current options unless the last build already matches.</summary>
        private async Task<string?> BuildRp2350Async()
        {
            if (_rpUf2 != null && _rpUf2Settings == Rp2350Settings && File.Exists(_rpUf2)) return _rpUf2;

            var (ide, core, pioUsb) = Rp2350Tools();
            if (!ide)
            {
                ShowRp2350Status("No Arduino tools found: set them up in the window, then try again.");
                OfferArduinoTools(leonardo: false, then: null);
                return null;
            }
            if ((core == null || !pioUsb) && !await InstallRp2350PartsAsync()) return null;

            ShowRp2350Status("Building the firmware… (the first build takes a minute or two)");
            SetRpBoard(BoardState.Building, $"Building {Rp2350Setup.SketchName(Rp2350UsesRawHid)}", "Compiling the firmware on your PC");
            string settings = Rp2350Settings;
            var result = await Rp2350Setup.BuildAsync(Rp2350UsesRawHid, Rp2350DpPin);
            if (!result.Success) { ShowRp2350Status("Build failed: " + LastLines(result.Output)); SetRpBoard(BoardState.Error, "Build failed", "See the message under the buttons", hold: true); return null; }
            _rpUf2 = result.Uf2Path;
            _rpUf2Settings = settings;
            return _rpUf2;
        }

        /// <summary>Frees the board: Whales' own COM / Raw HID connection to it would block the reboot and the flash.</summary>
        private void ReleaseRp2350Connections()
        {
            var ports = Rp2350Setup.FindBoardPorts();
            if (connectedPort != null && ports.Contains(connectedPort)) DisconnectPort();
            if (MouseManager.ArduinoHid != null)
            {
                MouseManager.ArduinoHid.Dispose();
                MouseManager.ArduinoHid = null;
                UpdateHidStatus();
            }
        }

        private void RebootRp2350ToBoot()
        {
            if (Rp2350Setup.FindBootDrive() != null) { ShowRp2350Status("The board is already in BOOT mode."); return; }
            var ports = Rp2350Setup.FindBoardPorts();
            if (ports.Count == 0) { ShowRp2350Status("No board running Whales firmware found. Hold BOOT while plugging it in instead."); return; }
            ReleaseRp2350Connections();
            ShowRp2350Status(Rp2350Setup.RebootToBoot(ports[0])
                ? $"Rebooting the board on {ports[0]} into BOOT mode…"
                : $"Couldn't open {ports[0]}. Hold BOOT while plugging the board in instead.");
        }

        private async Task BuildAndFlashRp2350Async()
        {
            if (_rpBusy) return;
            _rpBusy = true;
            if (_rpFlashButton != null) _rpFlashButton.IsEnabled = false;
            try
            {
                string? uf2 = await BuildRp2350Async();
                if (uf2 == null) return;

                // Find the BOOT drive: reboot a board already running Whales firmware, else wait for the user to hold BOOT
                var drive = Rp2350Setup.FindBootDrive();
                if (drive == null)
                {
                    var ports = Rp2350Setup.FindBoardPorts();
                    if (ports.Count > 0)
                    {
                        ReleaseRp2350Connections();
                        Rp2350Setup.RebootToBoot(ports[0]);
                    }
                    var end = DateTime.UtcNow.AddSeconds(60);
                    while ((drive = Rp2350Setup.FindBootDrive()) == null && DateTime.UtcNow < end)
                    {
                        int left = (int)Math.Ceiling((end - DateTime.UtcNow).TotalSeconds);
                        ShowRp2350Status(ports.Count > 0
                            ? $"Built. Rebooting the board into BOOT mode… ({left})"
                            : $"Built. Now hold the board's BOOT button while plugging it in… ({left})");
                        if (_rpDriveText != null) _rpDriveText.Text = "Waiting for the RP2350 drive…";
                        if (_rpBoard?.State != BoardState.WaitingBoot)
                            SetRpBoard(BoardState.WaitingBoot, "Waiting for BOOT mode", ports.Count > 0 ? "Rebooting the board" : "Hold the BOOT button while plugging the board in");
                        await Task.Delay(500);
                    }
                    if (drive == null) { ShowRp2350Status("No RP2350 drive showed up. Hold BOOT while plugging the board in, then press Build and flash again."); SetRpBoard(BoardState.Error, "The board didn't show up", "Hold BOOT while plugging it in, then try again", hold: true); return; }
                }

                string driveName = drive.Name.TrimEnd('\\');
                if (MessageBox.Show($"Flash {Rp2350Setup.SketchName(Rp2350UsesRawHid)} to the RP2350 on drive {driveName}?\n\nThis replaces the firmware currently on the board.",
                        Rp2350Page, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    ShowRp2350Status("Not flashed.");
                    return;
                }

                if (Dictionary.toggleState.TryGetValue("RP2350 Backup Firmware", out var backupOn) && backupOn == true)
                {
                    string backup = Path.Combine(Rp2350Setup.BackupFolder, $"rp2350_backup_{DateTime.Now:yyyyMMdd_HHmmss}.uf2");
                    ShowRp2350Status("Backing up the current firmware… (up to a minute)");
                    SetRpBoard(BoardState.Downloading, "Backing up the current firmware", "Copying it from the board to your PC");
                    var saved = await Rp2350Setup.BackupAsync(backup);
                    if (saved.Success)
                        ShowRp2350Status($"Backed up to {backup}");
                    else if (MessageBox.Show($"Couldn't back up the current firmware:\n{LastLines(saved.Output)}\n\nFlash anyway?",
                                 Rp2350Page, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    {
                        ShowRp2350Status("Not flashed.");
                        return;
                    }
                    drive = Rp2350Setup.FindBootDrive() ?? drive;
                }

                string backedUp = _rpStatus?.Text.StartsWith("Backed up") == true ? _rpStatus.Text + "\n" : "";
                ShowRp2350Status(backedUp + $"Flashing to {driveName}…");
                SetRpBoard(BoardState.Uploading, $"Flashing {Rp2350Setup.SketchName(Rp2350UsesRawHid)}", $"Copying the firmware to drive {driveName}");
                var flashed = await Rp2350Setup.FlashAsync(uf2, drive);
                if (!flashed.Success) { ShowRp2350Status(backedUp + "Flashing failed: " + flashed.Output); SetRpBoard(BoardState.Error, "Flashing failed", flashed.Output, hold: true); return; }

                // Wait for the new firmware's COM port
                ShowRp2350Status(backedUp + "Flashed. Waiting for the board to restart…");
                SetRpBoard(BoardState.Waiting, "Flashed", "Waiting for the board to restart");
                string? port = null;
                var until = DateTime.UtcNow.AddSeconds(15);
                while (DateTime.UtcNow < until && (port = Rp2350Setup.FindBoardPorts().FirstOrDefault()) == null)
                    await Task.Delay(500);

                ShowRp2350Status(backedUp + (port != null
                    ? $"Done: the board runs Whales RP2350 firmware ({(Rp2350UsesRawHid ? "Raw HID" : "COM port")}) on {port}. Plug your mouse into it, then press \"Use it in Whales\"."
                    : "Flashed. The board didn't show up again yet: unplug it and plug it back in."));
                SetRpBoard(port != null ? BoardState.Done : BoardState.Error,
                    port != null ? $"Whales firmware running on {port}" : "The board didn't come back yet",
                    port != null ? (Rp2350UsesRawHid ? "Controlled over Raw HID" : "Controlled over the COM port") : "Unplug it and plug it back in", hold: true);
                if (port != null)
                {
                    await Task.Delay(500);
                    await CheckRp2350Async();
                }
            }
            finally
            {
                _rpBusy = false;
                if (_rpFlashButton != null) _rpFlashButton.IsEnabled = true;
                RefreshRp2350Board();
            }
        }

        private async Task CheckRp2350Async()
        {
            if (_rpInfoText == null) return;
            var ports = Rp2350Setup.FindBoardPorts();
            if (ports.Count == 0) { _rpInfoText.Text = "No RP2350 board found. Flash it first (step 2), or plug it in."; return; }

            // Whales may hold the COM port; let go of it while asking
            string? reconnect = connectedPort != null && ports.Contains(connectedPort) ? connectedPort : null;
            if (reconnect != null) DisconnectPort();

            _rpInfoText.Text = "Asking the board…";
            var lines = new List<string>();
            foreach (var port in ports)
            {
                string? info = await Rp2350Setup.QueryInfoAsync(port);
                lines.Add(info == null ? $"{port}: no answer (not running Whales firmware?)" : $"{port}: {DescribeRp2350Info(info)}");
            }
            _rpInfoText.Text = string.Join("\n", lines);
            bool answered = lines.Any(l => l.Contains("Whales RP2350 firmware"));
            bool mouse = lines.Any(l => l.Contains(" found ("));
            SetRpBoard(answered ? BoardState.Done : BoardState.Error,
                answered ? (mouse ? "Board and mouse found" : "Board found, no mouse yet") : "The board didn't answer",
                answered ? (mouse ? "Press Use it in Whales" : "Plug your mouse into the board's USB-A port") : "Is it running Whales firmware? Flash it in step 2", hold: true);
            if (answered && mouse) for (int i = 0; i < 3; i++) { _rpBoard?.Pulse(); await Task.Delay(140); }

            if (reconnect != null) ConnectPort(reconnect);
        }

        /// <summary>"WHALES RP2350 1.0 COM mouse=046d:c08b layout=report id=2 x=16-bit ... reports=12" → readable text.</summary>
        private static string DescribeRp2350Info(string info)
        {
            var m = Regex.Match(info, @"WHALES RP2350 (?<ver>\S+) (?<mode>\S+) mouse=(?<mouse>\S+) layout=(?<layout>.*?) reports=(?<reports>\d+)");
            if (!m.Success) return info;
            string mode = m.Groups["mode"].Value == "RAWHID" ? "Raw HID" : "COM port";
            string mouse = m.Groups["mouse"].Value == "0000:0000"
                ? "no mouse plugged into the USB-A port yet"
                : $"mouse {m.Groups["mouse"].Value} found ({m.Groups["layout"].Value}), {m.Groups["reports"].Value} reports so far";
            return $"Whales RP2350 firmware {m.Groups["ver"].Value}, controlled over {mode}; {mouse}.";
        }

        private void UseRp2350InWhales()
        {
            var ports = Rp2350Setup.FindBoardPorts();
            bool rawHid = Rp2350UsesRawHid;
            if (uiManager.D_MouseMovementMethod != null)
                SelectDropdownValue(uiManager.D_MouseMovementMethod, rawHid ? "Arduino (Raw HID)" : "Arduino");

            if (rawHid)
                ConnectArduinoHidDevice(showMessageIfMissing: true);
            else if (ports.Count > 0)
                ConnectPort(ports[0]);
            else
                new NoticeBar("No RP2350 board found. Plug it in, then pick its port on the Device page.", 5000).Show();

            UpdateHidStatus();
            UpdateStatus();
            ShowPage("Device");
        }

        private async Task SaveRp2350FileAsync(bool uf2)
        {
            if (_rpBusy) return;
            if (!uf2)
            {
                string name = Rp2350Setup.SketchName(Rp2350UsesRawHid);
                SaveSketchAs(name, Rp2350Setup.Generate(Rp2350UsesRawHid, Rp2350DpPin));
                return;
            }

            _rpBusy = true;
            string? built;
            try { built = await BuildRp2350Async(); }
            finally { _rpBusy = false; }
            if (built == null) return;

            var dialog = new SaveFileDialog
            {
                FileName = Path.GetFileName(built).Replace(".ino.uf2", ".uf2"),
                Filter = "UF2 firmware (*.uf2)|*.uf2",
                Title = "Save firmware"
            };
            if (dialog.ShowDialog(this) != true) { ShowRp2350Status("Built."); return; }
            try
            {
                File.Copy(built, dialog.FileName, overwrite: true);
                ShowRp2350Status($"Saved {Path.GetFileName(dialog.FileName)}. To flash it yourself: hold BOOT while plugging the board in, then copy the file to the RP2350 drive.");
            }
            catch (Exception ex)
            {
                ShowRp2350Status($"Couldn't save: {ex.Message}");
            }
        }

        private void DisposeRp2350Setup()
        {
            _rpTimer?.Stop();
        }

        #endregion
    }
}
