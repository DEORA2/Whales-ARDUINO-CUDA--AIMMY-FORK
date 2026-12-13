using Whales2.Class;
using Whales2.MouseMovementLibraries.HidDeviceSupport;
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
    /// Raw HID control and the chosen board, finds every RP2350 board that is plugged in, gets it into BOOT mode,
    /// flashes it with picotool by its serial number (or over its BOOT drive), checks which mouse it sees, and connects
    /// Whales to it.
    /// </summary>
    public partial class MainWindow
    {
        private const string Rp2350Page = "RP2350 setup";
        // The D+ list's label for GPIO 12, kept from before the board list so saved settings still match
        private const string WaveshareUsbAPin = "GPIO 12 (Waveshare)";

        private ADropdown? _rpControlDropdown, _rpBoardDropdown, _rpPinDropdown;
        private TextBlock? _rpToolsText, _rpBoardNote, _rpDriveText, _rpStatus, _rpInfoText;
        private Button? _rpFlashButton;
        private DispatcherTimer? _rpTimer;
        private bool _rpBusy;
        private bool _rpScanning;        // a board scan is running: the next timer tick skips its own
        private string? _rpUf2;          // last build
        private string? _rpUf2Settings;  // control + board it was built with
        private BoardAnimation? _rpBoard;
        private DateTime _rpBoardHoldUntil;   // keeps a result (done / problem) on screen for a while

        // INFO answers per board (instance ID): true = it answered as Whales firmware. Forgotten when the board goes away.
        private readonly Dictionary<string, bool> _rpWhalesAnswer = new(StringComparer.OrdinalIgnoreCase);
        // Boards (instance ID) the user already agreed to reboot into BOOT mode, so they're asked once
        private readonly HashSet<string> _rpRebootAllowed = new(StringComparer.OrdinalIgnoreCase);

        private FrameworkElement BuildRp2350SetupPage()
        {
            var root = new StackPanel { Margin = PageMargin, MaxWidth = 860 };

            var back = MakeButton("Back to Device", () => ShowPage("Device"));
            back.HorizontalAlignment = HorizontalAlignment.Left;
            back.Margin = new Thickness(4, 0, 0, 12);
            root.Children.Add(back);

            // Intro + tools
            var intro = new CardBuilder(this, "Set up your RP2350",
                "For any RP2350 board with a USB-A port, such as the Waveshare RP2350-USB-A. Your mouse plugs into the USB-A port and passes " +
                "through to the PC, and Whales adds its moves on top. The firmware reads your mouse's layout by itself: nothing to record.");
            var testing = Paragraph("In testing: this hasn't been tried on many boards and mice yet. Keep \"Back up the current firmware first\" on " +
                "so you can put your old firmware back, and report problems on GitHub.");
            testing.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x3B));
            testing.FontWeight = FontWeights.SemiBold;
            intro.AddElement(testing);
            _rpToolsText = Paragraph("");
            intro.AddElement(_rpToolsText);
            intro.AddAction("Install missing parts", "Adds the RP2350 boards package and the Pico PIO USB library to the Arduino tools",
                () => { if (_rpBusy) ShowRp2350Status("Wait until the build or flash is done."); else _ = InstallRp2350PartsAsync(); });
            root.Children.Add(intro.Root);

            // 1. Options. Settings from before the board list had only the D+ pin: a pin other than the Waveshare's meant
            // a board of the user's own, so that becomes "Other board" (see the end of this method)
            string? savedBoard = Dictionary.dropdownState["RP2350 Board"]?.ToString();
            int? savedPin = ParseRp2350Pin(Dictionary.dropdownState["RP2350 Host Pin"]?.ToString());
            var waveshare = Rp2350Setup.DefaultBoard;
            bool pinOnlySettings = savedBoard == waveshare.Name && savedPin is int pinBefore && pinBefore != waveshare.DpPin;

            var pins = new List<string>();
            for (int p = 0; p <= Rp2350Setup.MaxOtherDpPin; p++) pins.Add(Rp2350PinLabel(p));
            var boardNote = Paragraph("");
            boardNote.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x3B));
            _rpBoardNote = boardNote;
            var options = new CardBuilder(this, "1. Choose your board and how Whales controls it")
                .AddDropdown("RP2350 Control", "Control over", "COM port: the \"Arduino\" device type. Raw HID: the \"RP2350 (Raw HID)\" device type, no COM port needed",
                    new[] { ControlCom, ControlRawHid }, d => _rpControlDropdown = d)
                .AddDropdown("RP2350 Board", "Board", "Your RP2350 board with the USB-A port. Not in the list? Pick Other board and choose its D+ pin",
                    Rp2350Setup.Boards.Select(b => b.Name).Append(Rp2350Setup.OtherBoard), d =>
                    {
                        _rpBoardDropdown = d;
                        d.DropdownBox.SelectionChanged += (_, _) => Rp2350BoardChanged();
                    })
                .AddDropdown("RP2350 Host Pin", "USB-A D+ pin", "The GPIO wired to the USB-A port's D+ (D- is the next pin). GPIO 30 and up only exist on the bigger RP2350B chip",
                    pins, d =>
                    {
                        _rpPinDropdown = d;
                        d.DropdownBox.SelectionChanged += (_, _) => UpdateRp2350BoardNote();
                    }, when: () => Rp2350BoardName == Rp2350Setup.OtherBoard)
                .AddElement(boardNote, when: () => !SelectedRp2350Board.Tested)
                .AddToggle("RP2350 Backup Firmware", "Back up the current firmware first",
                    "Saves what's on the board to a .uf2 before flashing, so you can put it back");
            root.Children.Add(options.Root);

            // 2. Build and flash
            var flash = new CardBuilder(this, "2. Build and flash",
                "Plug the board into the PC. Whales reboots a board running Whales firmware into BOOT mode by itself, and asks before rebooting " +
                "any other board. If it isn't found, hold the board's BOOT button while plugging it in.");
            _rpBoard = new BoardAnimation(BoardKind.Rp2350);
            _rpBoard.SetState(BoardState.Idle, "RP2350 with a USB-A port", "Your mouse plugs into the board's USB-A port, the board plugs into your PC");
            flash.AddElement(_rpBoard);
            _rpDriveText = Paragraph("Looking for the board…");
            flash.AddElement(_rpDriveText);
            _rpFlashButton = MakeButton("Build and flash", () => _ = BuildAndFlashRp2350Async(), primary: true);
            flash.AddElement(ButtonRow(
                _rpFlashButton,
                MakeButton("Reboot to BOOT mode", () => _ = RebootRp2350ToBootAsync()),
                MakeButton("Save .uf2…", () => _ = SaveRp2350FileAsync(uf2: true)),
                MakeButton("Save .ino…", () => _ = SaveRp2350FileAsync(uf2: false))));
            _rpStatus = Paragraph("");
            flash.AddElement(_rpStatus);
            root.Children.Add(flash.Root);

            // 3. Check and use
            var use = new CardBuilder(this, "3. Check it and use it", "Plug your mouse into the board's USB-A port first");
            use.AddElement(ButtonRow(
                MakeButton("Check board", () => _ = CheckRp2350Async()),
                MakeButton("Use it in Whales", () => _ = UseRp2350InWhalesAsync(), primary: true)));
            _rpInfoText = Paragraph("");
            use.AddElement(_rpInfoText);
            root.Children.Add(use.Root);

            _rpTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _rpTimer.Tick += (_, _) => { if (_currentPage == Rp2350Page) _ = RefreshRp2350BoardAsync(); };
            _rpTimer.Start();

            // Runs after BuildPages has put the saved choices back into the dropdowns
            if (pinOnlySettings)
                Dispatcher.BeginInvoke(() =>
                {
                    if (_rpBoardDropdown != null && Rp2350BoardName == waveshare.Name) SelectDropdownValue(_rpBoardDropdown, Rp2350Setup.OtherBoard);
                }, DispatcherPriority.Background);

            RefreshRp2350Tools();
            UpdateRp2350BoardNote();
            return MakeScrollPage(root);
        }

        #region RP2350 helpers

        private bool Rp2350UsesRawHid => SelectedText(_rpControlDropdown) == ControlRawHid;

        private string? Rp2350BoardName
        {
            get
            {
                string? saved = Dictionary.dropdownState["RP2350 Board"]?.ToString();
                return SelectedText(_rpBoardDropdown) ?? saved;
            }
        }

        /// <summary>The board to build for: a listed one, or "Other board" with the chosen D+ pin.</summary>
        private Rp2350Setup.Rp2350Board SelectedRp2350Board
        {
            get
            {
                string? name = Rp2350BoardName;
                if (Rp2350Setup.FindBoard(name) is { } listed) return listed;
                if (name != Rp2350Setup.OtherBoard) return Rp2350Setup.DefaultBoard;
                string? savedPin = Dictionary.dropdownState["RP2350 Host Pin"]?.ToString();
                return Rp2350Setup.OtherBoardWith(ParseRp2350Pin(SelectedText(_rpPinDropdown) ?? savedPin) ?? Rp2350Setup.DefaultBoard.DpPin);
            }
        }

        /// <summary>The GPIO number in a D+ list entry ("GPIO 24", "GPIO 12 (Waveshare)"), or null.</summary>
        private static int? ParseRp2350Pin(string? text)
        {
            var m = Regex.Match(text ?? "", @"\d+");
            return m.Success && int.TryParse(m.Value, out int pin) && pin >= 0 && pin <= Rp2350Setup.MaxOtherDpPin ? pin : null;
        }

        private static string Rp2350PinLabel(int pin) => pin == Rp2350Setup.DefaultBoard.DpPin ? WaveshareUsbAPin : $"GPIO {pin}";

        private string Rp2350Settings => $"{Rp2350UsesRawHid}|{SelectedRp2350Board}";

        private void Rp2350BoardChanged()
        {
            // Picking a listed board also points the D+ list at its pin: "Other board" starts from there, and the saved
            // pin never disagrees with a listed board (which would look like settings from before the board list)
            if (_pagesBuilt && !_suppressDropdownSideEffects && _rpPinDropdown != null && Rp2350Setup.FindBoard(SelectedText(_rpBoardDropdown)) is { } board)
                SelectDropdownValue(_rpPinDropdown, Rp2350PinLabel(board.DpPin));
            UpdateRp2350BoardNote();
            if (_pagesBuilt) RefreshConditionalRows();
        }

        /// <summary>The "untested" note under the board: what Whales builds for it.</summary>
        private void UpdateRp2350BoardNote()
        {
            if (_rpBoardNote == null) return;
            var board = SelectedRp2350Board;
            string chip = board.Rp2350B ? "RP2350B" : "RP2350A";
            string power = board.VbusEnPin >= 0 ? $", switches the port's power on with GPIO {board.VbusEnPin}" : "";
            _rpBoardNote.Text = board.Name == Rp2350Setup.OtherBoard
                ? $"Untested: Whales builds for D+ on GPIO {board.DpPin} and D- on GPIO {board.DpPin + 1}, for the {chip}. " +
                  "If your board switches the USB-A port's power with a pin, Whales doesn't turn it on."
                : $"Untested: Whales hasn't been tried on this board yet. It builds for D+ on GPIO {board.DpPin} and D- on GPIO {board.DpPin + 1}{power}, for the {chip}.";
        }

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

        /// <summary>Every board that could be an RP2350, found off the window's thread.</summary>
        private static Task<List<UsbBoard>> ScanRp2350Async() => Task.Run(() => Rp2350Setup.FindBoards());

        /// <summary>The once-a-second check: lists what's plugged in. Skipped while a scan or a build / flash is running.</summary>
        private async Task RefreshRp2350BoardAsync()
        {
            if (_rpDriveText == null || _rpBusy || _rpScanning) return;
            _rpScanning = true;
            List<UsbBoard> boards;
            DriveInfo? drive;
            try
            {
                (boards, drive) = await Task.Run(() =>
                {
                    var found = Rp2350Setup.FindBoards();
                    // The drive letter only matters (and the drive scan only runs) with a board in BOOT mode
                    return (found, found.Any(b => b.State == Rp2350State.Boot) ? Rp2350Setup.FindBootDrive() : null);
                });
            }
            catch { return; }
            finally { _rpScanning = false; }
            if (_rpBusy) return;   // a build or flash started meanwhile: it shows its own progress
            ShowRp2350Boards(boards, drive);
        }

        private void ShowRp2350Boards(List<UsbBoard> boards, DriveInfo? drive)
        {
            // Replugged or reflashed boards are asked again
            foreach (var gone in _rpWhalesAnswer.Keys.Where(k => !boards.Any(b => b.InstanceId.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList())
                _rpWhalesAnswer.Remove(gone);

            if (_rpDriveText == null) return;
            int inBoot = boards.Count(b => b.State == Rp2350State.Boot);
            string? driveName = drive != null && inBoot == 1 ? drive.Name.TrimEnd('\\') : null;
            _rpDriveText.Text = boards.Count == 0
                ? "No RP2350 found. Hold BOOT while plugging it in."
                : string.Join("\n", boards.Select(b => DescribeRp2350Board(b, driveName)));
            if (inBoot > 1) _rpDriveText.Text += "\nLeave only one board in BOOT mode to flash it.";

            if (DateTime.UtcNow <= _rpBoardHoldUntil) return;
            var top = boards.FirstOrDefault();   // BOOT mode first, then Whales firmware, other boards, the rest
            switch (top?.State)
            {
                case Rp2350State.Boot:
                    SetRpBoard(BoardState.WaitingBoot, driveName != null ? $"In BOOT mode on drive {driveName}" : "In BOOT mode",
                        inBoot > 1 ? $"{inBoot} boards in BOOT mode: leave only one" : "Ready to flash");
                    break;
                case Rp2350State.Whales:
                    SetRpBoard(BoardState.Live, $"RP2350 on {top.Port}", RebootsWithoutAsking(top) ? "Running Whales firmware" : "Probably running Whales firmware");
                    break;
                case Rp2350State.Other:
                    SetRpBoard(BoardState.Idle, top.Port != null ? $"Board on {top.Port}" : $"Board {top.Label}", "Build and flash asks before rebooting it");
                    break;
                case Rp2350State.NeedsButton:
                    SetRpBoard(BoardState.Idle, $"Board {top.Label}", "Hold BOOT while plugging it in to flash it");
                    break;
                case Rp2350State.BootRp2040:
                    SetRpBoard(BoardState.Error, "RP2040 in BOOT mode", "That's not an RP2350");
                    break;
                default:
                    SetRpBoard(BoardState.Idle, "No RP2350 found", "Plug it in, or hold BOOT while plugging it in to flash it");
                    break;
            }
        }

        /// <summary>One line of the board list.</summary>
        private string DescribeRp2350Board(UsbBoard b, string? driveName) => b.State switch
        {
            Rp2350State.Boot => $"RP2350 in BOOT mode ({b.ShortId}){(driveName != null ? $" on drive {driveName}" : "")}: ready to flash.",
            Rp2350State.Whales when RebootsWithoutAsking(b) => $"RP2350 running Whales firmware on {b.Port}.",
            Rp2350State.Whales when _rpWhalesAnswer.ContainsKey(b.InstanceId) =>
                $"Board on {b.Port} ({b.Label}) that didn't answer as Whales firmware: Build and flash asks before rebooting it.",
            Rp2350State.Whales => $"RP2350 on {b.Port}, probably running Whales firmware (Check board makes sure).",
            Rp2350State.Other when b.Port != null => $"Board on {b.Port} ({b.Label}), maybe an RP2350: Build and flash asks before rebooting it.",
            Rp2350State.Other => $"Board {b.Label} ({b.ShortId}), maybe an RP2350: Build and flash asks before rebooting it.",
            Rp2350State.NeedsButton => $"Board {b.Label} ({b.ShortId}) has no COM port. If it's your RP2350, hold BOOT while plugging it in.",
            Rp2350State.BootRp2040 => $"RP2040 in BOOT mode ({b.ShortId}): that's an RP2040, not an RP2350. Unplug it and plug it back in to restart it.",
            _ => ""
        };

        /// <summary>The board answered INFO as Whales firmware.</summary>
        private bool RebootsWithoutAsking(UsbBoard b) => _rpWhalesAnswer.TryGetValue(b.InstanceId, out bool whales) && whales;

        /// <summary>The board to put into BOOT mode: one that answers INFO as Whales firmware if there is one (every
        /// Adafruit TinyUSB sketch shares Whales firmware's 239A:CAFE, so each is asked), else the first other candidate
        /// (the user is asked before that one is rebooted). Null when nothing can be rebooted.</summary>
        private async Task<UsbBoard?> PickRebootTargetAsync(List<UsbBoard> boards)
        {
            var candidates = boards.Where(b => b.CanReboot).ToList();
            foreach (var b in candidates.Where(b => b.State == Rp2350State.Whales && b.Port != null))
            {
                if (RebootsWithoutAsking(b)) return b;
                if (_rpWhalesAnswer.ContainsKey(b.InstanceId)) continue;   // asked already: not Whales firmware
                // INFO needs the port: let go of Whales' own connection to it while asking
                string? reconnect = string.Equals(connectedPort, b.Port, StringComparison.OrdinalIgnoreCase) ? connectedPort : null;
                if (reconnect != null) DisconnectPort();
                ShowRp2350Status($"Asking the board on {b.Port} what it runs…");
                if (await IsWhalesFirmwareAsync(b)) return b;
                if (reconnect != null) ConnectPort(reconnect, quiet: true);
            }
            return candidates.FirstOrDefault(b => !_rpWhalesAnswer.ContainsKey(b.InstanceId)) ?? candidates.FirstOrDefault();
        }

        /// <summary>Asks the board on its COM port whether it runs Whales firmware (once; the answer is kept while it stays
        /// plugged in). Whales' own connection to that port must be closed first.</summary>
        private async Task<bool> IsWhalesFirmwareAsync(UsbBoard board)
        {
            if (RebootsWithoutAsking(board)) return true;
            if (board.Port == null) return false;
            bool whales = await Rp2350Setup.QueryInfoAsync(board.Port) != null;
            _rpWhalesAnswer[board.InstanceId] = whales;
            return whales;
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

            // Build and flash / Save .uf2 call this while they hold the busy flag: give it back as it was
            bool wasBusy = _rpBusy;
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
                _rpBusy = wasBusy;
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

            var board = SelectedRp2350Board;
            ShowRp2350Status("Building the firmware… (the first build takes a minute or two)");
            SetRpBoard(BoardState.Building, $"Building {Rp2350Setup.SketchName(Rp2350UsesRawHid)}", $"Compiling the firmware for the {board.Name} on your PC");
            string settings = Rp2350Settings;
            var result = await Rp2350Setup.BuildAsync(Rp2350UsesRawHid, board);
            if (!result.Success) { ShowRp2350Status("Build failed: " + LastLines(result.Output)); SetRpBoard(BoardState.Error, "Build failed", "See the message under the buttons", hold: true); return null; }
            _rpUf2 = result.Uf2Path;
            _rpUf2Settings = settings;
            return _rpUf2;
        }

        /// <summary>Frees the board: Whales' own COM / Raw HID connection to it would block the reboot and the flash.</summary>
        private void ReleaseRp2350Connections(string? port)
        {
            if (connectedPort != null && port != null && string.Equals(connectedPort, port, StringComparison.OrdinalIgnoreCase)) DisconnectPort();
            // A Raw HID connection to a Leonardo doesn't hold the RP2350, so it stays
            if (MouseManager.ArduinoHid != null && MouseManager.ArduinoHid.Board != RawHidBoard.Leonardo)
            {
                MouseManager.ArduinoHid.Dispose();
                MouseManager.ArduinoHid = null;
                UpdateHidStatus();
            }
        }

        private enum Rp2350Reboot { InBoot, Declined, NotRp2350, Failed }

        /// <summary>
        /// Gets a board into BOOT mode and waits for it to show up there with the same serial number. Whales firmware
        /// (checked with INFO) is rebooted straight away; any other board only after the user says yes, through its reset
        /// interface (picotool) when it has one, else the 1200-baud reset on its COM port.
        /// </summary>
        private async Task<(Rp2350Reboot Result, UsbBoard? Boot, string Problem)> RebootRp2350Async(UsbBoard board)
        {
            // INFO needs the COM port, so Whales' own connection to it is closed first (and reopened if the user says no)
            string? reconnect = board.Port != null && string.Equals(connectedPort, board.Port, StringComparison.OrdinalIgnoreCase) ? connectedPort : null;
            if (reconnect != null) DisconnectPort();

            string where = board.Port != null ? $"the board on {board.Port}" : $"the board {board.Label}";
            if (board.State == Rp2350State.Whales && board.Port != null)
            {
                ShowRp2350Status($"Asking {where} what it runs…");
                await IsWhalesFirmwareAsync(board);
            }
            bool whales = RebootsWithoutAsking(board);
            if (!whales && !_rpRebootAllowed.Contains(board.InstanceId))
            {
                if (MessageBox.Show(
                        $"Reboot {where} ({board.Label}, USB {board.UsbId}) into BOOT mode?\n\n" +
                        "It isn't running Whales firmware, so Whales can't tell yet whether it's an RP2350. Only say Yes if it's the RP2350 board " +
                        "you want to flash: other boards can restart into their own update mode.",
                        Rp2350Page, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    if (reconnect != null) ConnectPort(reconnect, quiet: true);
                    return (Rp2350Reboot.Declined, null, "");
                }
                _rpRebootAllowed.Add(board.InstanceId);
            }

            ReleaseRp2350Connections(board.Port);
            var bootBefore = (await ScanRp2350Async()).Where(b => b.State is Rp2350State.Boot or Rp2350State.BootRp2040).Select(b => b.InstanceId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            ShowRp2350Status($"Rebooting {where} into BOOT mode…");
            bool sent = false;
            string problem = "";
            if (!whales && board.HasResetInterface && Rp2350Setup.HasPicotool)
            {
                var r = await Rp2350Setup.PicotoolRebootToBootAsync(board);
                sent = r.Success;
                if (!sent) problem = "picotool couldn't reboot it" + (r.Output.Length > 0 ? ": " + LastLines(r.Output, 1) : ".");
            }
            if (!sent && board.Port != null)
            {
                string port = board.Port;
                sent = await Task.Run(() => Rp2350Setup.RebootToBoot(port));
                if (!sent) problem = $"Couldn't open {port} (another program may be using it).";
            }
            if (!sent) return (Rp2350Reboot.Failed, null, problem.Length > 0 ? problem : "Whales has no way to reboot it.");

            // Wait for it in BOOT mode: the same serial number; for a board without one, the only new board in BOOT mode
            var end = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < end)
            {
                await Task.Delay(400);
                var nowInBoot = (await ScanRp2350Async()).Where(b => b.State is Rp2350State.Boot or Rp2350State.BootRp2040).ToList();
                var fresh = nowInBoot.Where(b => !bootBefore.Contains(b.InstanceId)).ToList();
                var match = board.Serial != null
                    ? nowInBoot.FirstOrDefault(b => string.Equals(b.Serial, board.Serial, StringComparison.OrdinalIgnoreCase))
                    : fresh.Count == 1 ? fresh[0] : null;
                if (match?.State == Rp2350State.Boot) return (Rp2350Reboot.InBoot, match, "");
                if (match?.State == Rp2350State.BootRp2040) return (Rp2350Reboot.NotRp2350, match, "");
                int left = (int)Math.Ceiling((end - DateTime.UtcNow).TotalSeconds);
                ShowRp2350Status($"Rebooting {where} into BOOT mode… ({left})");
            }
            return (Rp2350Reboot.Failed, null, $"{char.ToUpper(where[0])}{where[1..]} didn't show up in BOOT mode.");
        }

        private async Task RebootRp2350ToBootAsync()
        {
            if (_rpBusy) return;
            _rpBusy = true;
            try
            {
                var boards = await ScanRp2350Async();
                if (boards.Any(b => b.State == Rp2350State.Boot)) { ShowRp2350Status("The board is already in BOOT mode."); return; }
                var target = await PickRebootTargetAsync(boards);
                if (target == null)
                {
                    ShowRp2350Status(boards.Any(b => b.State == Rp2350State.NeedsButton)
                        ? "The board has no COM port Whales can reboot it through. Hold BOOT while plugging it in instead."
                        : "No board Whales can reboot found. Hold BOOT while plugging it in instead.");
                    return;
                }
                SetRpBoard(BoardState.WaitingBoot, "Rebooting into BOOT mode", target.Port != null ? $"The board on {target.Port}" : "");
                var (result, inBoot, problem) = await RebootRp2350Async(target);
                switch (result)
                {
                    case Rp2350Reboot.InBoot:
                        ShowRp2350Status($"The board is in BOOT mode ({inBoot!.ShortId}): ready to flash.");
                        break;
                    case Rp2350Reboot.Declined:
                        ShowRp2350Status("Not rebooted.");
                        break;
                    case Rp2350Reboot.NotRp2350:
                        ShowRp2350Status("That board is an RP2040, not an RP2350: Whales firmware doesn't run on it. Unplug it and plug it back in to restart it.");
                        SetRpBoard(BoardState.Error, "That's an RP2040", "Not an RP2350", hold: true);
                        break;
                    default:
                        ShowRp2350Status(problem + " Hold BOOT while plugging the board in instead.");
                        SetRpBoard(BoardState.Error, "Not in BOOT mode", "Hold BOOT while plugging it in", hold: true);
                        break;
                }
            }
            finally
            {
                _rpBusy = false;
                _ = RefreshRp2350BoardAsync();
            }
        }

        /// <summary>The single RP2350 in BOOT mode to flash: already there, rebooted into it, or put there by the user
        /// holding BOOT. Null (with the reason on the page) when none shows up or more than one is in BOOT mode.</summary>
        private async Task<UsbBoard?> GetRp2350InBootAsync()
        {
            var boards = await ScanRp2350Async();
            var inBoot = boards.Where(b => b.State == Rp2350State.Boot).ToList();
            if (inBoot.Count == 0)
            {
                string waiting = "Built. Now hold the board's BOOT button while plugging it in…";
                var target = await PickRebootTargetAsync(boards);
                if (target != null)
                {
                    SetRpBoard(BoardState.WaitingBoot, "Waiting for BOOT mode", "Rebooting the board");
                    var (result, boot, problem) = await RebootRp2350Async(target);
                    switch (result)
                    {
                        case Rp2350Reboot.Declined:
                            ShowRp2350Status("Not flashed.");
                            return null;
                        case Rp2350Reboot.NotRp2350:
                            ShowRp2350Status("That board is an RP2040, not an RP2350: Whales firmware doesn't run on it. Not flashed. Unplug it and plug it back in to restart it.");
                            SetRpBoard(BoardState.Error, "That's an RP2040", "Not an RP2350: not flashed", hold: true);
                            return null;
                        case Rp2350Reboot.InBoot:
                            inBoot = new List<UsbBoard> { boot! };
                            break;
                        default:
                            waiting = problem + " Hold the board's BOOT button while plugging it in…";
                            break;
                    }
                }

                // Wait for the user to put it into BOOT mode
                var end = DateTime.UtcNow.AddSeconds(60);
                while (inBoot.Count == 0 && DateTime.UtcNow < end)
                {
                    int left = (int)Math.Ceiling((end - DateTime.UtcNow).TotalSeconds);
                    ShowRp2350Status($"{waiting} ({left})");
                    if (_rpBoard?.State != BoardState.WaitingBoot)
                        SetRpBoard(BoardState.WaitingBoot, "Waiting for BOOT mode", "Hold the BOOT button while plugging the board in");
                    await Task.Delay(500);
                    boards = await ScanRp2350Async();
                    inBoot = boards.Where(b => b.State == Rp2350State.Boot).ToList();
                    if (_rpDriveText != null)
                        _rpDriveText.Text = boards.Any(b => b.State == Rp2350State.BootRp2040)
                            ? "An RP2040 is in BOOT mode: that's not an RP2350. Waiting for the RP2350…"
                            : "Waiting for the RP2350 in BOOT mode…";
                }
                if (inBoot.Count == 0)
                {
                    ShowRp2350Status("No RP2350 showed up in BOOT mode. Hold BOOT while plugging the board in, then press Build and flash again.");
                    SetRpBoard(BoardState.Error, "The board didn't show up", "Hold BOOT while plugging it in, then try again", hold: true);
                    return null;
                }
            }

            // Another board can be in BOOT mode too: picking the wrong one isn't worth the risk
            inBoot = (await ScanRp2350Async()).Where(b => b.State == Rp2350State.Boot).ToList();
            if (inBoot.Count != 1)
            {
                ShowRp2350Status(inBoot.Count == 0
                    ? "The board left BOOT mode. Press Build and flash again."
                    : $"{inBoot.Count} RP2350 boards are in BOOT mode. Leave only the one you want to flash in BOOT mode (unplug the others), then press Build and flash again.");
                SetRpBoard(BoardState.Error, inBoot.Count == 0 ? "The board left BOOT mode" : "More than one board in BOOT mode",
                    inBoot.Count == 0 ? "Try again" : "Leave only one in BOOT mode", hold: true);
                return null;
            }
            return inBoot[0];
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

                // Asked before the board is touched: a board rebooted into BOOT mode stays there (and its mouse stops)
                // until something is flashed or it's restarted
                string name = Rp2350Setup.SketchName(Rp2350UsesRawHid);
                if (MessageBox.Show($"Flash {name} to your RP2350?\n\nThis replaces the firmware currently on the board.",
                        Rp2350Page, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    ShowRp2350Status("Not flashed.");
                    return;
                }

                // Get the board into BOOT mode: it may be there already, run Whales firmware (rebooted), run something
                // else (rebooted after asking), or need the BOOT button
                var target = await GetRp2350InBootAsync();
                if (target == null) return;
                if (_rpDriveText != null) _rpDriveText.Text = $"RP2350 in BOOT mode ({target.ShortId}).";

                if (Dictionary.toggleState.TryGetValue("RP2350 Backup Firmware", out var backupOn) && backupOn == true)
                {
                    string backup = Path.Combine(Rp2350Setup.BackupFolder, $"rp2350_backup_{DateTime.Now:yyyyMMdd_HHmmss}.uf2");
                    ShowRp2350Status("Backing up the current firmware… (a minute or more on boards with a lot of flash)");
                    SetRpBoard(BoardState.Downloading, "Backing up the current firmware", "Copying it from the board to your PC");
                    var saved = await Rp2350Setup.BackupAsync(backup, target.Serial);
                    if (saved.Success)
                        ShowRp2350Status($"Backed up to {backup}");
                    else if (MessageBox.Show($"Couldn't back up the current firmware:\n{LastLines(saved.Output)}\n\nFlash anyway?",
                                 Rp2350Page, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    {
                        // Put the board back into its old firmware rather than leaving it (and its mouse) in BOOT mode
                        var restarted = await Rp2350Setup.RebootToApplicationAsync(target.Serial);
                        ShowRp2350Status(restarted.Success
                            ? "Not flashed. The board restarted into the firmware it had."
                            : "Not flashed. The board is still in BOOT mode: unplug it and plug it back in to restart it.");
                        return;
                    }
                }

                // picotool picks the board by its serial number and needs no drive letter; the BOOT drive is the fallback
                string backedUp = _rpStatus?.Text.StartsWith("Backed up") == true ? _rpStatus.Text + "\n" : "";
                var flashed = new ArduinoUploader.Outcome(false, "picotool wasn't found (it comes with the RP2350 boards package).");
                if (target.Serial != null && Rp2350Setup.HasPicotool)
                {
                    ShowRp2350Status(backedUp + $"Flashing the RP2350 ({target.ShortId})…");
                    SetRpBoard(BoardState.Uploading, $"Flashing {name}", "Writing and checking the firmware with picotool");
                    flashed = await Rp2350Setup.FlashWithPicotoolAsync(uf2, target.Serial);
                }
                if (!flashed.Success)
                {
                    string picotoolProblem = LastLines(flashed.Output);
                    var drive = await Task.Run(() => Rp2350Setup.FindBootDrive());
                    bool stillOne = (await ScanRp2350Async()).Count(b => b.State == Rp2350State.Boot) == 1;
                    if (drive != null && stillOne)
                    {
                        string driveName = drive.Name.TrimEnd('\\');
                        ShowRp2350Status(backedUp + $"Flashing to {driveName}…");
                        SetRpBoard(BoardState.Uploading, $"Flashing {name}", $"Copying the firmware to drive {driveName}");
                        flashed = await Rp2350Setup.FlashAsync(uf2, drive);
                        if (!flashed.Success) flashed = flashed with { Output = $"{flashed.Output} (picotool: {picotoolProblem})" };
                    }
                    else
                    {
                        flashed = flashed with { Output = picotoolProblem + (drive == null ? " The board's BOOT drive wasn't found either." : "") };
                    }
                }
                if (!flashed.Success) { ShowRp2350Status(backedUp + "Flashing failed: " + flashed.Output); SetRpBoard(BoardState.Error, "Flashing failed", flashed.Output, hold: true); return; }

                // Wait for the same board to come back with the new firmware's COM port
                ShowRp2350Status(backedUp + "Flashed. Waiting for the board to restart…");
                SetRpBoard(BoardState.Waiting, "Flashed", "Waiting for the board to restart");
                string? port = null;
                var until = DateTime.UtcNow.AddSeconds(20);
                while (DateTime.UtcNow < until && port == null)
                {
                    await Task.Delay(500);
                    var back = (await ScanRp2350Async()).FirstOrDefault(b => b.Port != null && b.State != Rp2350State.Boot &&
                        (target.Serial != null ? string.Equals(b.Serial, target.Serial, StringComparison.OrdinalIgnoreCase) : b.State == Rp2350State.Whales));
                    port = back?.Port;
                }

                ShowRp2350Status(backedUp + (port != null
                    ? $"Done: the board runs Whales RP2350 firmware ({(Rp2350UsesRawHid ? "Raw HID" : "COM port")}) on {port}. Plug your mouse into it, then press \"Use it in Whales\"."
                    : "Flashed. The board didn't show up again yet: unplug it and plug it back in."));
                SetRpBoard(port != null ? BoardState.Done : BoardState.Error,
                    port != null ? $"Whales firmware running on {port}" : "The board didn't come back yet",
                    port != null ? (Rp2350UsesRawHid ? "Controlled over Raw HID" : "Controlled over the COM port") : "Unplug it and plug it back in", hold: true);
                if (port != null)
                {
                    await Task.Delay(500);
                    await CheckRp2350Async(duringFlash: true);
                }
            }
            finally
            {
                _rpBusy = false;
                if (_rpFlashButton != null) _rpFlashButton.IsEnabled = true;
                _ = RefreshRp2350BoardAsync();
            }
        }

        private async Task CheckRp2350Async(bool duringFlash = false)
        {
            if (_rpInfoText == null) return;
            if (duringFlash) { await CheckRp2350CoreAsync(); return; }
            if (_rpBusy) { _rpInfoText.Text = "Wait until the build or flash is done."; return; }
            // Holds the busy flag so Build and flash can't start while this has the COM port
            _rpBusy = true;
            try { await CheckRp2350CoreAsync(); }
            finally { _rpBusy = false; }
        }

        private async Task CheckRp2350CoreAsync()
        {
            if (_rpInfoText == null) return;
            var boards = await ScanRp2350Async();
            var whales = boards.Where(b => b.State == Rp2350State.Whales && b.Port != null).ToList();
            if (whales.Count == 0)
            {
                _rpInfoText.Text = boards.Any(b => b.State == Rp2350State.Boot)
                    ? "The board is in BOOT mode: flash it first (step 2), or unplug it and plug it back in."
                    : "No board running Whales firmware found. Flash it first (step 2), or plug it in.";
                return;
            }

            // Whales may hold the COM port; let go of it while asking
            string? reconnect = whales.Any(b => string.Equals(b.Port, connectedPort, StringComparison.OrdinalIgnoreCase)) ? connectedPort : null;
            if (reconnect != null) DisconnectPort();

            _rpInfoText.Text = "Asking the board…";
            var lines = new List<string>();
            foreach (var board in whales)
            {
                string? info = await Rp2350Setup.QueryInfoAsync(board.Port!);
                _rpWhalesAnswer[board.InstanceId] = info != null;
                lines.Add(info == null ? $"{board.Port}: no answer (not running Whales firmware?)" : $"{board.Port}: {DescribeRp2350Info(info)}");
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
            string layout = m.Groups["layout"].Value;
            // Firmware 1.1+: "not usable (046d:c31c): <why>" when something is plugged in but has no mouse movement
            var notUsable = Regex.Match(layout, @"^not usable \((?<id>[0-9a-fA-F]{4}:[0-9a-fA-F]{4})\): (?<why>.+)$");
            string mouse = m.Groups["mouse"].Value != "0000:0000"
                ? $"mouse {m.Groups["mouse"].Value} found ({layout}), {m.Groups["reports"].Value} reports so far"
                : notUsable.Success
                    ? $"the USB device {notUsable.Groups["id"].Value} in its USB-A port can't be used as a mouse ({notUsable.Groups["why"].Value})"
                    : "no mouse plugged into the USB-A port yet";
            return $"Whales RP2350 firmware {m.Groups["ver"].Value}, controlled over {mode}; {mouse}.";
        }

        private async Task UseRp2350InWhalesAsync()
        {
            // A board that answered INFO as Whales firmware first: other Adafruit TinyUSB sketches share its 239A:CAFE
            var ports = (await ScanRp2350Async()).Where(b => b.State == Rp2350State.Whales && b.Port != null)
                .OrderByDescending(RebootsWithoutAsking).Select(b => b.Port!).ToList();
            bool rawHid = Rp2350UsesRawHid;
            SelectMouseMethodQuietly(rawHid ? "RP2350 (Raw HID)" : "Arduino");

            if (rawHid)
                ConnectArduinoHidDevice(showMessageIfMissing: true, RawHidBoard.Rp2350);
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
                SaveSketchAs(name, Rp2350Setup.Generate(Rp2350UsesRawHid, SelectedRp2350Board));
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
