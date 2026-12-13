using Whales2.Class;
using Whales2.MouseMovementLibraries.HidDeviceSupport;
using Whales2.MouseMovementLibraries.SketchBuilder;
using Other;
using Whales2.UILibrary;
using Class;
using Microsoft.Win32;
using System.IO;
using System.IO.Ports;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Ellipse = System.Windows.Shapes.Ellipse;
using Shape = System.Windows.Shapes.Shape;
using UILibrary;
using InputLogic;
using Visuality;

namespace Whales2
{
    /// <summary>
    /// Sketch builder page (opened from the Device page): records the user's mouse through the USB Host Shield one
    /// action at a time, works out its report layout, and generates a pass-through sketch controlled over the COM
    /// port or Raw HID, which it can compile and upload with the installed Arduino IDE.
    /// </summary>
    public partial class MainWindow
    {
        private const string SketchPage = "Sketch builder";
        private const string ControlCom = "COM port";
        private const string ControlRawHid = "Raw HID";
        private static readonly TimeSpan RecordDuration = TimeSpan.FromSeconds(2.5);
        private const int CountdownSeconds = 5;

        private ADropdown? _sketchPortDropdown;
        private ADropdown? _sketchControlDropdown;
        private TextBlock? _loggerStatus, _readStatus, _latestReport, _layoutText, _sketchStatus, _sketchToolsText;
        private FrameworkElement? _sketchToolsButton;
        private Button? _readButton, _useButton;
        private TextBox? _sketchPreview;

        private ReportCapture? _capture;
        private readonly object _captureLock = new();
        private readonly Dictionary<CaptureStep, List<HidReport>> _captures = new();
        private CaptureStep? _recordingStep;
        private List<HidReport>? _recordingBuffer;
        private readonly Dictionary<int, HidReport> _lastReports = new();   // the last report from each endpoint
        private bool _shieldDeviceSeen;   // the report logger said a mouse is connected to the shield
        private bool _uploadRunning;
        private readonly Dictionary<CaptureStep, TextBlock> _stepStatus = new();
        private readonly List<Button> _recordButtons = new();
        private MouseReportLayout? _layout;
        private int _reportCount;

        // Recording with a countdown (one action, or every action in a row)
        private CancellationTokenSource? _recordCts;
        private bool _recordingAll;
        private Button? _recordAllButton;
        private BoardAnimation? _sketchBoard;
        private Border? _livePanel;
        private TextBlock? _liveStep, _liveTitle, _liveText, _liveCount;
        private Ellipse? _liveRing;
        private const double LiveRingSize = 86, LiveRingThickness = 6;

        // "Set it all up": logger → record → pass-through sketch, with no clicking in between
        private bool _autoSetupRunning;
        private bool _shieldInitFailed;   // the report logger said "USB Host Shield init failed"
        private const int MouseWaitSeconds = 180;
        private TaskCompletionSource<Key>? _keyChoice;   // R / Enter while the panel asks
        private enum RecordOutcome { Good, Problem, Stopped, NoReports, NotReading, ShieldFailed }
        private CancellationTokenSource? _setupCts;   // Esc while "Set it all up" checks the tools (before the board changes)

        private static readonly (CaptureStep Step, string Instruction)[] RecordSteps =
        {
            (CaptureStep.Neutral, "Click the left button once and let go, then keep the mouse still"),
            (CaptureStep.LeftClick, "Press and hold the left button"),
            (CaptureStep.RightClick, "Press and hold the right button"),
            (CaptureStep.WheelUp, "Scroll the wheel up a few notches"),
            (CaptureStep.WheelDown, "Scroll the wheel down a few notches"),
            (CaptureStep.MoveRight, "Move the mouse to the right, steadily"),
            (CaptureStep.MoveLeft, "Move the mouse to the left, steadily"),
            (CaptureStep.MoveUp, "Move the mouse up (away from you), steadily"),
            (CaptureStep.MoveDown, "Move the mouse down (towards you), steadily")
        };

        private FrameworkElement BuildSketchBuilderPage()
        {
            var root = new StackPanel { Margin = PageMargin, MaxWidth = 860 };

            // Intro
            var back = MakeButton("Back to Device", () => ShowPage("Device"));
            back.HorizontalAlignment = HorizontalAlignment.Left;
            back.Margin = new Thickness(4, 0, 0, 12);
            root.Children.Add(back);

            var intro = new CardBuilder(this, "Make a sketch for your board",
                "For an Arduino Leonardo with a USB Host Shield: your real mouse plugs into the shield and passes through, and Whales can move it. " +
                "Record your mouse once, then generate a sketch controlled over the COM port or Raw HID.");
            _sketchBoard = new BoardAnimation(BoardKind.ArduinoLeonardo);
            _sketchBoard.SetState(BoardState.Idle, "Arduino Leonardo + USB Host Shield", "Your mouse plugs into the shield, the Leonardo plugs into your PC");
            intro.AddElement(_sketchBoard);
            _sketchToolsText = Paragraph("");
            intro.AddElement(_sketchToolsText);
            _sketchToolsButton = ButtonRow(MakeButton("Set up the Arduino IDE", () => OfferArduinoTools(leonardo: true, then: null), primary: true));
            intro.AddElement(_sketchToolsButton);
            RefreshSketchToolsText();
            intro.AddDropdown("Sketch Board Port", "Board's COM port", "The Leonardo's port, for uploading and reading the mouse",
                Array.Empty<string>(), d => _sketchPortDropdown = d);
            intro.AddAction("Refresh ports", "Update the list after plugging the board in", RefreshSketchPorts);
            root.Children.Add(intro.Root);

            // 1. Report logger
            var logger = new CardBuilder(this, "1. Upload the report logger",
                "A small sketch that prints what your mouse sends. While it's on the board your mouse doesn't move the cursor, so " +
                "\"Set it all up\" does every step in one go: logger, recording, then your sketch. Start with your mouse plugged into the PC, " +
                "and move it to the USB Host Shield when Whales asks. After that nothing needs clicking, and the mouse stays in the shield: " +
                "it works through the board at the end. Mouse already in the shield? Press F9 to start.");
            var loggerButtons = ButtonRow(
                MakeButton("Set it all up (F9)", () => _ = AutoSetupAsync(), primary: true),
                MakeButton("Upload logger only", () =>
                {
                    if (!SetupHasBoard(_loggerStatus)) _ = UploadSketchAsync("whales_report_logger", SketchTemplates.ReportLogger, _loggerStatus!, afterUpload: null);
                }),
                MakeButton("Basic sketch", () => { if (!SetupHasBoard(_loggerStatus)) _ = BasicSketchButtonAsync(); }),
                MakeButton("Save .ino…", () => SaveSketchAs("whales_report_logger", SketchTemplates.ReportLogger)));
            logger.AddElement(loggerButtons);
            logger.AddElement(Paragraph("Basic sketch: works with any mouse straight away, without recording (3 buttons, wheel, 8-bit movement). " +
                "Handy to get your mouse back, or if recording doesn't work out."));
            _loggerStatus = Paragraph("");
            logger.AddElement(_loggerStatus);
            root.Children.Add(logger.Root);

            // 2. Read the mouse
            var read = new CardBuilder(this, "2. Read your mouse", "Whales listens to the report logger on the board's COM port");
            _readButton = MakeButton("Start reading", () => { if (!SetupHasBoard(_readStatus)) ToggleReading(); }, primary: true);
            read.AddElement(ButtonRow(_readButton));
            _readStatus = Paragraph("Not reading.");
            read.AddElement(_readStatus);
            _latestReport = Paragraph("");
            _latestReport.FontFamily = new FontFamily("Consolas");
            read.AddElement(_latestReport);
            root.Children.Add(read.Root);

            // 3. Record each action
            var record = new CardBuilder(this, "3. Record each action",
                $"Record everything walks through every action with a {CountdownSeconds}-second countdown before each, so one mouse is enough. " +
                $"Or record a single action again with its own button. Esc stops.");
            _recordAllButton = MakeButton("Record everything", () => _ = RecordEverythingAsync(), primary: true);
            record.AddElement(ButtonRow(_recordAllButton));
            record.AddElement(BuildLivePanel());
            foreach (var (step, instruction) in RecordSteps)
                record.AddElement(MakeRecordRow(step, instruction));
            root.Children.Add(record.Root);

            // 4. Result
            var result = new CardBuilder(this, "4. Your mouse's layout", "Worked out from the recordings");
            _layoutText = Paragraph("Record every action above to see the result.");
            result.AddElement(_layoutText);
            root.Children.Add(result.Root);

            // 5. Sketch
            var make = new CardBuilder(this, "5. Make your sketch", "Upload it to the board, then use it in Whales")
                .AddDropdown("Sketch Control", "Control over", "COM port: the \"Arduino\" device type. Raw HID: \"Arduino (Raw HID)\", no COM port needed",
                    new[] { ControlCom, ControlRawHid }, d =>
                    {
                        _sketchControlDropdown = d;
                        d.DropdownBox.SelectionChanged += (_, _) => UpdateSketchPreview();
                    });
            _useButton = MakeButton("Use it in Whales", () =>
            {
                if (SetupHasBoard(_sketchStatus)) return;
                if (_layout == null) { ShowSketchStatus("Record every action first (step 3), then upload the sketch."); return; }
                UseSketchInWhales();
            });
            make.AddElement(ButtonRow(
                MakeButton("Upload to board", () =>
                {
                    if (SetupHasBoard(_sketchStatus)) return;
                    if (_layout == null) { ShowSketchStatus("Record every action first (step 3)."); return; }
                    _ = UploadSketchAsync(CurrentSketchName, CurrentSketch()!, _sketchStatus!,
                        afterUpload: () => ShowSketchStatus(_sketchStatus!.Text + "\nNow press \"Use it in Whales\"."));
                }, primary: true),
                MakeButton("Save .ino…", () =>
                {
                    if (_layout == null) { ShowSketchStatus("Record every action first (step 3)."); return; }
                    SaveSketchAs(CurrentSketchName, CurrentSketch()!);
                }),
                MakeButton("Copy", () =>
                {
                    if (_layout == null) { ShowSketchStatus("Record every action first (step 3)."); return; }
                    Clipboard.SetText(CurrentSketch()!);
                    ShowSketchStatus("Copied to the clipboard.");
                }),
                _useButton));
            _sketchStatus = Paragraph("");
            make.AddElement(_sketchStatus);
            _sketchPreview = new TextBox
            {
                IsReadOnly = true,
                VerticalContentAlignment = VerticalAlignment.Top,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Height = 280,
                Margin = new Thickness(14, 6, 14, 10),
                Padding = new Thickness(8),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = Res<Brush>("UI.KeyBg"),
                Foreground = Res<Brush>("UI.TextSoft"),
                BorderBrush = Res<Brush>("UI.Box"),
                Text = "// The sketch appears here once your mouse is recorded."
            };
            make.AddElement(_sketchPreview);
            root.Children.Add(make.Root);

            // Esc stops a recording (the mouse may be in the shield, so the keyboard is the easy way)
            PreviewKeyDown += (_, e) =>
            {
                if (_currentPage != SketchPage) return;
                if (e.Key == Key.F9 && !_autoSetupRunning && !_arduinoSetupRunning && _recordCts == null && _keyChoice == null)
                {
                    // Starts "Set it all up" from the keyboard, for a mouse that's already in the shield
                    _ = AutoSetupAsync();
                    e.Handled = true;
                }
                else if (e.Key == Key.Escape && _recordCts != null)
                {
                    _recordCts.Cancel();
                    e.Handled = true;
                }
                else if (e.Key == Key.Escape && _setupCts != null && _keyChoice == null)
                {
                    _setupCts.Cancel();   // stops installs / the check compile; an upload that has started finishes
                    e.Handled = true;
                }
                else if (_keyChoice != null && e.Key is Key.R or Key.Enter or Key.Escape)
                {
                    _keyChoice.TrySetResult(e.Key);
                    e.Handled = true;
                }
            };

            RefreshSketchPorts();
            return MakeScrollPage(root);
        }

        #region Sketch builder helpers

        /// <summary>What the page says about the Arduino tools, and the set-up button when there are none.</summary>
        private void RefreshSketchToolsText()
        {
            if (_sketchToolsText == null) return;
            bool ready = ArduinoUploader.IsAvailable;
            _sketchToolsText.Text = ready
                ? "Arduino tools found: Whales compiles and uploads the sketches for you. The first time, it also installs the HID-Project and USB Host Shield Library 2.0 libraries they need (needs the internet)."
                : "No Arduino tools found. Whales can set up the latest Arduino IDE for you (from Arduino's GitHub, about " +
                  $"{UpdateManager.FormatSize(ArduinoIdeSetup.Fallback.Zip.Size)}, no installer or admin rights), or install it yourself. " +
                  "You can also save each sketch and upload it with the Arduino IDE (board: Arduino Leonardo).";
            if (_sketchToolsButton != null) _sketchToolsButton.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        }

        private bool SketchUsesRawHid => SelectedText(_sketchControlDropdown) == ControlRawHid;
        private string CurrentSketchName => SketchUsesRawHid ? "whales_mouse_rawhid" : "whales_mouse_com";
        private string? CurrentSketch() =>
            _layout == null ? null : SketchUsesRawHid ? SketchTemplates.RawHid(_layout) : SketchTemplates.Com(_layout);
        private string? SketchPort => SelectedText(_sketchPortDropdown);

        private TextBlock Paragraph(string text)
        {
            var t = MakeSmall(text, 12.5);
            t.TextWrapping = TextWrapping.Wrap;
            t.Margin = new Thickness(14, 4, 14, 8);
            return t;
        }

        private static StackPanel ButtonRow(params Button[] buttons)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 6, 14, 6) };
            foreach (var b in buttons)
            {
                b.Margin = new Thickness(0, 0, 8, 0);
                row.Children.Add(b);
            }
            return row;
        }

        private void ShowSketchStatus(string text)
        {
            if (_sketchStatus != null) _sketchStatus.Text = text;
        }

        private void RefreshSketchPorts()
        {
            if (_sketchPortDropdown == null) return;
            string? saved = Dictionary.dropdownState["Sketch Board Port"]?.ToString();
            var box = _sketchPortDropdown.DropdownBox;
            box.Items.Clear();
            foreach (var port in SerialPort.GetPortNames().Distinct().OrderBy(p => p.Length).ThenBy(p => p))
                AddDropdownItem(_sketchPortDropdown, port);
            if (!SelectDropdownValue(_sketchPortDropdown, saved) && box.Items.Count > 0)
            {
                // The saved port is missing (none chosen yet, or the board is resetting / came back on another port):
                // the port Windows names as an Arduino; with nothing chosen yet, else the first one. A guess is never
                // saved as the user's choice, so it can't stick, and while a chosen board is away nothing is selected.
                string? arduino = ArduinoUploader.FindArduinoPort();
                bool picked = arduino != null && SelectDropdownValue(_sketchPortDropdown, arduino);
                if (!picked && string.IsNullOrEmpty(saved)) box.SelectedIndex = 0;
                Dictionary.dropdownState["Sketch Board Port"] = saved ?? "";
            }
        }

        private FrameworkElement MakeRecordRow(CaptureStep step, string instruction)
        {
            var grid = new Grid { Margin = new Thickness(14, 4, 14, 4), MinHeight = 42 };
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock
            {
                Text = MouseReportAnalyzer.StepTitle(step),
                FontFamily = Res<FontFamily>("UIFont"),
                FontSize = 14,
                FontWeight = FontWeights.Medium,
                Foreground = Res<Brush>("UI.Text")
            });
            text.Children.Add(MakeSmall(instruction));
            grid.Children.Add(text);

            var status = MakeSmall("Not recorded");
            status.VerticalAlignment = VerticalAlignment.Center;
            status.Margin = new Thickness(12, 0, 12, 0);
            Grid.SetColumn(status, 1);
            grid.Children.Add(status);
            _stepStatus[step] = status;

            var button = MakeButton("Record", () => _ = RecordStepAsync(step));
            button.Height = 30;
            button.MinWidth = 96;
            button.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(button, 2);
            grid.Children.Add(button);
            _recordButtons.Add(button);
            return grid;
        }

        private void SaveSketchAs(string name, string code)
        {
            var dialog = new SaveFileDialog
            {
                FileName = name + ".ino",
                Filter = "Arduino sketch (*.ino)|*.ino",
                Title = "Save sketch"
            };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                File.WriteAllText(dialog.FileName, code);
                new NoticeBar($"Saved {Path.GetFileName(dialog.FileName)}. The Arduino IDE needs it in a folder with the same name.", 5000).Show();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Couldn't save the sketch: {ex.Message}", "Sketch builder");
            }
        }

        /// <summary>Compiles and uploads a sketch to the board's port with the Arduino IDE (after asking, unless the
        /// user already agreed to it). True when it's on the board.</summary>
        private async Task<bool> UploadSketchAsync(string name, string code, TextBlock status, Action? afterUpload, bool confirm = true)
        {
            string? port = SketchPort;
            if (string.IsNullOrEmpty(port) || !SerialPort.GetPortNames().Contains(port))
            {
                // None chosen, or the chosen port is gone (the board came back on another port): the port Windows has for an Arduino
                if ((await Task.Run(() => ArduinoUploader.FindArduinoPort(fresh: true))) is string found)
                {
                    port = found;
                    if (_sketchPortDropdown != null) SelectDropdownValue(_sketchPortDropdown, found);
                }
            }
            if (string.IsNullOrEmpty(port)) { status.Text = "Pick the board's COM port at the top first."; return false; }
            if (!ArduinoUploader.IsAvailable)
            {
                status.Text = "No Arduino tools found: set them up in the window, then try again (or use \"Save .ino…\" and the Arduino IDE).";
                OfferArduinoTools(leonardo: true, then: null);
                return false;
            }
            if (_uploadRunning) { status.Text = "Another upload is running. Wait for it to finish."; return false; }
            if (confirm && MessageBox.Show($"Upload {name} to the board on {port}?\n\nThis replaces the sketch currently on that board.",
                    "Sketch builder", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return false;

            _uploadRunning = true;
            try
            {
                // How Whales was connected to the board, to connect again if the upload fails (the old sketch stays on it)
                string? previousCom = connectedPort;
                bool previousRawHid = MouseManager.ArduinoHid?.IsConnected == true && MouseManager.ArduinoHid.Board != RawHidBoard.Rp2350;
                var portsBefore = SerialPort.GetPortNames();

                // The port must be free: stop reading the mouse, and disconnect Whales' own connections to the board
                bool hadPortOpen = _capture != null || connectedPort == port;
                StopReading();
                if (connectedPort == port) DisconnectPort();
                // (a Raw HID connection to an RP2350 doesn't hold the Leonardo, so it stays)
                if (MouseManager.ArduinoHid != null && MouseManager.ArduinoHid.Board != RawHidBoard.Rp2350) { MouseManager.ArduinoHid.Dispose(); MouseManager.ArduinoHid = null; UpdateHidStatus(); }
                if (await PortInUseAsync(port, hadPortOpen) is string busy)
                {
                    status.Text = busy;
                    _sketchBoard?.SetState(BoardState.Error, $"{port} is in use", "Close the other program, then try again");
                    await ReconnectAfterFailedUploadAsync(previousCom, previousRawHid);
                    return false;
                }

                status.Text = $"Compiling and uploading to {port}… (this takes up to a minute)";
                _sketchBoard?.SetState(BoardState.Uploading, $"Uploading {name}", $"Compiling and sending it to the board on {port}");
                string ino = ArduinoUploader.Save(name, code);
                var outcome = await ArduinoUploader.CompileAsync(ino, code, port, line =>
                {
                    status.Text = line;
                    if (_autoSetupRunning && _liveText != null) _liveText.Text = line;
                }, _setupCts?.Token ?? default);
                string log = Path.Combine(Path.GetDirectoryName(ino)!, "last_upload.log");
                try { File.WriteAllText(log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {name} -> {port}\n\n{outcome.Output}"); } catch { }

                if (outcome.Success)
                {
                    // The board restarts and can come back on another COM port: Windows tells boards apart by a USB serial
                    // number that depends on the sketch, so the logger and the mouse sketches each get a port of their own
                    status.Text = "Uploaded. Waiting for the board to start…";
                    if (_autoSetupRunning && _liveText != null) _liveText.Text = status.Text;
                    string? back = await WaitForBoardPortAsync(port, portsBefore, TimeSpan.FromSeconds(30));
                    if (back != null) Dictionary.dropdownState["Sketch Board Port"] = back;   // where the board really is now
                    RefreshSketchPorts();
                    status.Text = back == null
                        ? $"Uploaded to {port}, but the board hasn't shown up again yet. If it doesn't, unplug it and plug it back in. Saved a copy at {ino}"
                        : back == port ? $"Uploaded to {port}. Saved a copy at {ino}"
                                       : $"Uploaded. The board is on {back} now (it was on {port}). Saved a copy at {ino}";
                    _sketchBoard?.SetState(BoardState.Done, $"Uploaded {name}", $"The board on {back ?? port} is running it now");
                    afterUpload?.Invoke();
                    return true;
                }

                status.Text = "Upload failed: " + ExplainUploadFailure(outcome.Output, port) + $" Full output: {log}";
                _sketchBoard?.SetState(BoardState.Error, "Upload failed", "See the message under the buttons");
                RefreshSketchPorts(); // the Leonardo's port can change while it resets
                await ReconnectAfterFailedUploadAsync(previousCom, previousRawHid);
                return false;
            }
            finally
            {
                _uploadRunning = false;
            }
        }

        /// <summary>After an upload: the port the board comes back on once its sketch starts (any COM number), or null if
        /// it doesn't show up in time. Only this board counts: a port that's new since the upload, or the one uploaded to,
        /// never another board that was already plugged in. A port has to stay for over a second, so the bootloader's
        /// short-lived port (while the board resets) isn't taken for the board.</summary>
        private static async Task<string?> WaitForBoardPortAsync(string uploadedTo, string[] portsBefore, TimeSpan timeout)
        {
            var started = DateTime.UtcNow;
            string? candidate = null;
            var candidateSince = DateTime.MinValue;
            await Task.Delay(700);
            while (DateTime.UtcNow - started < timeout)
            {
                var boards = await ArduinoUploader.FindBoardPortsAsync(fresh: true);
                var mine = boards.Where(p => p == uploadedTo || !portsBefore.Contains(p)).ToList();
                string? pick = mine.FirstOrDefault(p => p != uploadedTo) ?? mine.FirstOrDefault();

                // A board Windows doesn't know as an Arduino: a port that's new since the upload, else the same one again
                if (pick == null && DateTime.UtcNow - started > TimeSpan.FromSeconds(3))
                {
                    var present = SerialPort.GetPortNames();
                    var added = present.Except(portsBefore).ToList();
                    pick = added.Count == 1 ? added[0] : present.Contains(uploadedTo) ? uploadedTo : null;
                }

                if (pick == null || pick != candidate) { candidate = pick; candidateSince = DateTime.UtcNow; }
                else if (DateTime.UtcNow - candidateSince >= TimeSpan.FromSeconds(1.2)) return candidate;
                await Task.Delay(500);
            }
            return candidate != null && SerialPort.GetPortNames().Contains(candidate) ? candidate : null;
        }

        /// <summary>After a failed upload the old sketch is still on the board (back on it once the board restarts):
        /// connect Whales to it again the way it was connected before.</summary>
        private async Task ReconnectAfterFailedUploadAsync(string? previousCom, bool previousRawHid)
        {
            if (previousCom == null && !previousRawHid) return;
            var until = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < until)
            {
                if (previousRawHid && ConnectArduinoHidDevice(showMessageIfMissing: false, RawHidBoard.Leonardo)) break;
                if (previousCom != null && SerialPort.GetPortNames().Contains(previousCom))
                {
                    ConnectPort(previousCom, quiet: true);
                    if (connectedPort == previousCom) break;
                }
                await Task.Delay(700);
            }
            UpdateHidStatus();
            UpdateStatus();
        }

        private void ToggleReading()
        {
            if (_capture != null) { StopReading(); return; }

            string? port = SketchPort;
            if (string.IsNullOrEmpty(port)) { _readStatus!.Text = "Pick the board's COM port at the top first."; return; }
            _shieldInitFailed = false;
            _shieldDeviceSeen = false;
            if (!OpenCapture(port)) return;
            _reportCount = 0;
            _readStatus!.Text = $"Reading {port}… move or click your mouse. If nothing shows, upload the report logger (step 1).";
            _readButton!.Content = "Stop reading";
            _sketchBoard?.SetState(BoardState.Live, $"Reading your mouse on {port}", "Each dot is a report from your mouse");
        }

        /// <summary>Opens the board's port to read the report logger. False (with the reason shown) when it can't.</summary>
        private bool OpenCapture(string port)
        {
            if (connectedPort == port) DisconnectPort();
            try
            {
                var capture = new ReportCapture(port);
                capture.ReportReceived += OnSketchReport;
                capture.StatusLine += line => Dispatcher.BeginInvoke(() =>
                {
                    _readStatus!.Text = $"Board says: {line}";
                    if (line.Contains("init failed", StringComparison.OrdinalIgnoreCase)) _shieldInitFailed = true;
                    if (line.StartsWith("Mouse connected", StringComparison.OrdinalIgnoreCase)) _shieldDeviceSeen = true;
                });
                capture.Open();
                _capture = capture;
                return true;
            }
            catch (Exception ex)
            {
                _readStatus!.Text = $"Couldn't open {port}: {ex.Message}";
                return false;
            }
        }

        /// <summary>The board restarted while being read (cable knocked, replugged): its old port handle is dead, so
        /// one try at reading it again on the port it has now (the wait loop calls this every second until it works).
        /// Doesn't stop a recording that's waiting.</summary>
        private async Task TryReopenCaptureAsync()
        {
            if (_capture != null)
            {
                var old = _capture;
                _capture = null;
                old.Dispose();
            }
            RefreshSketchPorts();
            string? port = SketchPort is string p && SerialPort.GetPortNames().Contains(p)
                ? p : (await ArduinoUploader.FindBoardPortsAsync(fresh: true)).FirstOrDefault();
            if (port == null || _uploadRunning || _capture != null) return;
            if (OpenCapture(port) && _sketchPortDropdown != null && SketchPort != port)
                SelectDropdownValue(_sketchPortDropdown, port);
        }

        private void StopReading()
        {
            _recordCts?.Cancel();
            var capture = _capture;
            _capture = null;
            if (capture != null && _sketchBoard?.State == BoardState.Live)
                _sketchBoard.SetState(BoardState.Idle, "Arduino Leonardo + USB Host Shield", "Not reading");
            capture?.Dispose();
            if (_readButton != null) _readButton.Content = "Start reading";
            if (_readStatus != null && capture != null) _readStatus.Text = "Stopped reading.";
        }

        private void OnSketchReport(HidReport report)
        {
            lock (_captureLock)
            {
                _reportCount++;
                _recordingBuffer?.Add(report);
                _lastReports[report.Endpoint] = report;
            }
            Dispatcher.BeginInvoke(() =>
            {
                _sketchBoard?.Pulse();
                if (_latestReport != null)
                    _latestReport.Text = $"Latest report ({_reportCount}): " + (report.Endpoint >= 0 ? $"E{report.Endpoint}: " : "") +
                                         string.Join(" ", report.Data.Select(b => b.ToString("X2")));
            });
        }

        /// <summary>Records one action again, after the countdown.</summary>
        private async Task RecordStepAsync(CaptureStep step)
        {
            if (_capture == null) { _stepStatus[step].Text = "Start reading first (step 2)"; return; }
            if (_recordCts != null) return;

            var cts = new CancellationTokenSource();
            _recordCts = cts;
            SetRecordingUi(busy: true);
            try
            {
                int index = Array.FindIndex(RecordSteps, s => s.Step == step) + 1;
                ShowLive(LiveMode.Countdown, $"Action {index}", $"Get ready: {MouseReportAnalyzer.StepTitle(step)}", "", CountdownSeconds.ToString());
                ScrollLivePanelIntoView();
                bool ok = await RecordWithCountdownAsync(step, index, cts.Token);
                AnalyzeRecordings();
                ShowLive(ok ? LiveMode.Done : LiveMode.Problem, "",
                    ok ? $"{MouseReportAnalyzer.StepTitle(step)} recorded" : "Nothing came from the board",
                    ok ? (_layout != null ? "Your mouse's layout is ready: make your sketch in step 5." : "") : "Check that your mouse is plugged into the shield, then try again.");
            }
            catch (OperationCanceledException)
            {
                _stepStatus[step].Text = _captures.ContainsKey(step) ? _stepStatus[step].Text : "Not recorded";
                ShowLive(LiveMode.Problem, "", "Stopped", "");
            }
            finally
            {
                _recordCts = null;
                SetRecordingUi(busy: false);
                RestoreSketchBoard();
            }
        }

        /// <summary>Records every action in a row: waits for the mouse to show up through the shield, then a
        /// countdown before each action. One mouse is enough: nothing needs clicking until it's done.</summary>
        private async Task<RecordOutcome> RecordEverythingAsync()
        {
            if (_recordCts != null) { _recordCts.Cancel(); return RecordOutcome.Stopped; }
            if (_capture == null)
            {
                ToggleReading();   // start reading on the board's port
                if (_capture == null)
                {
                    ShowLive(LiveMode.Problem, "", "Couldn't start reading", _readStatus?.Text ?? "Pick the board's COM port at the top first.");
                    return RecordOutcome.NotReading;
                }
            }

            var cts = new CancellationTokenSource();
            _recordCts = cts;
            _recordingAll = true;
            SetRecordingUi(busy: true);
            try
            {
                // 1. Wait until the mouse is in the shield: any report from it (a move or a click) will do
                int seen = _reportCount;
                string moveText = "Unplug it from the PC and plug it into the USB Host Shield on the Arduino, then move it or click once. " +
                                  "Already in the shield? Just move it. Recording starts by itself, with a countdown before each action" +
                                  (_autoSetupRunning ? ", and your mouse stays in the shield from now on."
                                                     : ". Plug it back into the PC afterwards if you need it to click.");
                ShowLive(LiveMode.Waiting, "Your turn", "Move your mouse to the board", moveText, MouseWaitSeconds.ToString());
                ScrollLivePanelIntoView();
                _sketchBoard?.SetState(BoardState.Waiting, "Waiting for your mouse", "Plug it into the USB Host Shield, then move it or click");
                System.Media.SystemSounds.Asterisk.Play();   // you may be reaching behind the PC: a sound says it's time
                var deadline = DateTime.UtcNow.AddSeconds(MouseWaitSeconds);
                int shown = MouseWaitSeconds;
                var nextPortCheck = DateTime.UtcNow.AddSeconds(1);
                bool toldConnected = false;
                while (_reportCount == seen)
                {
                    if (_shieldInitFailed) throw new ShieldNotStartedException();
                    if (DateTime.UtcNow > deadline) throw new TimeoutException();
                    if (DateTime.UtcNow > nextPortCheck)
                    {
                        nextPortCheck = DateTime.UtcNow.AddSeconds(1);
                        // The board restarted (its cable knocked or replugged while reaching behind the PC): read it again
                        if (_capture == null || !SerialPort.GetPortNames().Contains(_capture.PortName)) await TryReopenCaptureAsync();
                    }
                    if (_shieldDeviceSeen && !toldConnected && _liveText != null)
                    {
                        toldConnected = true;
                        _liveText.Text = "Whales sees your mouse in the USB Host Shield. Now move it or click once.";
                    }
                    int left = (int)Math.Ceiling((deadline - DateTime.UtcNow).TotalSeconds);
                    if (left != shown && _liveCount != null)
                    {
                        // Only the number changes, so the ring keeps breathing smoothly
                        shown = left;
                        _liveCount.Text = left.ToString();
                        _liveCount.FontSize = _liveCount.Text.Length > 2 ? 18 : 34;
                    }
                    await Task.Delay(100, cts.Token);
                }
                ShowLive(LiveMode.Done, "Your turn", "Got your mouse", "Keep it in the shield. The first countdown starts now.");
                await Task.Delay(900, cts.Token);   // let that click finish

                // 2. Every action, each after a countdown
                int recorded = 0;
                for (int i = 0; i < RecordSteps.Length; i++)
                    if (await RecordWithCountdownAsync(RecordSteps[i].Step, i + 1, cts.Token)) recorded++;

                AnalyzeRecordings();
                bool good = _layout != null;
                ShowLive(good ? LiveMode.Done : LiveMode.Problem, "",
                    good ? $"All {RecordSteps.Length} actions recorded"
                         : recorded == RecordSteps.Length ? "Recorded, but the layout didn't add up" : $"{recorded} of {RecordSteps.Length} actions recorded",
                    good ? "Your mouse's layout is ready. Make your sketch in step 5 (plug your mouse back into the PC if you need it to click)."
                         : "Some need recording again: see the rows below and the result in step 4.");
                _sketchBoard?.SetState(good ? BoardState.Done : BoardState.Error,
                    good ? "Your mouse is recorded" : "Some actions need recording again",
                    good ? _layout!.Describe() : "See step 4");
                return good ? RecordOutcome.Good : RecordOutcome.Problem;
            }
            catch (OperationCanceledException)
            {
                ShowLive(LiveMode.Problem, "", "Stopped", "Press Record everything to start again. Actions already recorded are kept.");
                return RecordOutcome.Stopped;
            }
            catch (ShieldNotStartedException)
            {
                StopReading();   // the next try opens the port again, after the board restarts
                ShowLive(LiveMode.Problem, "", "The USB Host Shield didn't start",
                    "The report logger says the shield's chip didn't answer, so no mouse can work through it yet. Check the shield sits " +
                    "firmly on the Leonardo with every pin in, then unplug the Leonardo's USB cable and plug it back in (the shield is only " +
                    "checked when the board starts). Then press F9 or Set it all up again.");
                _sketchBoard?.SetState(BoardState.Error, "The USB Host Shield didn't start", "Check it sits firmly on the Leonardo, then replug the board");
                return RecordOutcome.ShieldFailed;
            }
            catch (TimeoutException)
            {
                ShowLive(LiveMode.Problem, "", "Nothing came from the board",
                    "Is the report logger uploaded (step 1) and your mouse plugged into the USB Host Shield? Then press Record everything again.");
                _sketchBoard?.SetState(BoardState.Error, "No reports from the board", "Upload the report logger (step 1), then plug your mouse into the shield");
                return RecordOutcome.NoReports;
            }
            finally
            {
                _recordCts = null;
                _recordingAll = false;
                SetRecordingUi(busy: false);
                RestoreSketchBoard();
            }
        }

        /// <summary>After recording: the board picture goes back to what's true now (keeps a Done / Problem result).</summary>
        private void RestoreSketchBoard()
        {
            if (_sketchBoard == null || _sketchBoard.State is BoardState.Done or BoardState.Error) return;
            if (_layout != null)
                _sketchBoard.SetState(BoardState.Done, "Your mouse is recorded", _layout.Describe());
            else if (_capture != null)
                _sketchBoard.SetState(BoardState.Live, "Reading your mouse", "Each dot is a report from your mouse");
            else
                _sketchBoard.SetState(BoardState.Idle, "Arduino Leonardo + USB Host Shield", "Not reading");
        }

        /// <summary>Countdown, then records one action into _captures. False when the board sent nothing.</summary>
        private async Task<bool> RecordWithCountdownAsync(CaptureStep step, int index, CancellationToken token)
        {
            try
            {
                return await RecordWithCountdownCoreAsync(step, index, token);
            }
            catch (OperationCanceledException)
            {
                // Stopped part-way: the row shows what's actually kept, not "Recording…"
                _stepStatus[step].Text = _captures.TryGetValue(step, out var kept)
                    ? $"✓ {kept.Count} report{(kept.Count == 1 ? "" : "s")}" : "Not recorded";
                throw;
            }
        }

        private async Task<bool> RecordWithCountdownCoreAsync(CaptureStep step, int index, CancellationToken token)
        {
            string title = MouseReportAnalyzer.StepTitle(step);
            string instruction = RecordSteps.First(s => s.Step == step).Instruction;
            string stepLabel = _recordingAll ? $"Action {index} of {RecordSteps.Length}" : $"Action {index}";
            var status = _stepStatus[step];

            StartLiveRing(CountdownSeconds, accent: true);
            for (int n = CountdownSeconds; n > 0; n--)
            {
                ShowLive(LiveMode.Countdown, stepLabel, $"Get ready: {title}", instruction, n.ToString());
                status.Text = $"Starting in {n}…";
                _sketchBoard?.SetState(BoardState.Live, $"Get ready: {title}", $"Recording starts in {n}");
                await Task.Delay(1000, token);
            }

            var buffer = new List<HidReport>();
            List<HidReport> stateAtStart;
            lock (_captureLock)
            {
                stateAtStart = _lastReports.Values.ToList();
                _recordingStep = step;
                _recordingBuffer = buffer;
            }
            try
            {
                StartLiveRing(RecordDuration.TotalSeconds, accent: false);
                ShowLive(LiveMode.Recording, stepLabel, $"Recording: {title}", instruction, "REC");
                _sketchBoard?.SetState(BoardState.Recording, $"Recording: {title}", instruction);
                var end = DateTime.UtcNow + RecordDuration;
                while (DateTime.UtcNow < end)
                {
                    status.Text = $"Recording… {Math.Ceiling((end - DateTime.UtcNow).TotalSeconds):0}";
                    await Task.Delay(100, token);
                }
            }
            finally
            {
                lock (_captureLock) { _recordingStep = null; _recordingBuffer = null; }
            }

            List<HidReport> recorded;
            lock (_captureLock) recorded = buffer.ToList();

            // A held button sends one report when it goes down and nothing while it stays down: pressed during the
            // countdown and held, the mouse's last reports are what it's doing now
            if (recorded.Count == 0 && step is CaptureStep.LeftClick or CaptureStep.RightClick)
                recorded = stateAtStart;
            if (recorded.Count == 0)
            {
                if (step == CaptureStep.Neutral)
                {
                    // A mouse that's kept still sends nothing, which is what "at rest" means
                    _captures[step] = recorded;
                    status.Text = "✓ still";
                    return true;
                }
                _captures.Remove(step);   // so the analysis doesn't use an older recording of it
                status.Text = "Nothing received, try again";
                return false;
            }
            _captures[step] = recorded;
            status.Text = $"✓ {recorded.Count} report{(recorded.Count == 1 ? "" : "s")}";
            return true;
        }

        /// <summary>Scrolls so the countdown panel sits well inside the page, not at its bottom edge.</summary>
        private void ScrollLivePanelIntoView()
        {
            if (_livePanel == null) return;
            _livePanel.UpdateLayout();
            _livePanel.BringIntoView(new Rect(0, -120, _livePanel.ActualWidth, _livePanel.ActualHeight + 420));
        }

        private void SetRecordingUi(bool busy)
        {
            foreach (var b in _recordButtons) b.IsEnabled = !busy;
            if (_recordAllButton != null) _recordAllButton.Content = busy ? "Stop (Esc)" : "Record everything";
        }

        #region Live recording panel

        private enum LiveMode { Waiting, Countdown, Recording, Done, Problem }

        private FrameworkElement BuildLivePanel()
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());

            // Countdown ring with the number in the middle
            var ringHost = new Grid { Width = LiveRingSize, Height = LiveRingSize, Margin = new Thickness(0, 0, 18, 0), VerticalAlignment = VerticalAlignment.Center };
            ringHost.Children.Add(new Ellipse { Stroke = Res<Brush>("UI.Box"), StrokeThickness = LiveRingThickness });
            _liveRing = new Ellipse
            {
                StrokeThickness = LiveRingThickness,
                StrokeDashCap = PenLineCap.Round,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform(-90)
            };
            _liveRing.SetResourceReference(Shape.StrokeProperty, "ThemeColor");
            ringHost.Children.Add(_liveRing);
            _liveCount = new TextBlock
            {
                FontFamily = Res<FontFamily>("UIHeadFont"),
                FontSize = 34,
                FontWeight = FontWeights.Bold,
                Foreground = Res<Brush>("UI.Text"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(1, 1)
            };
            ringHost.Children.Add(_liveCount);
            grid.Children.Add(ringHost);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            _liveStep = MakeSmall("", 11.5);
            _liveStep.FontWeight = FontWeights.SemiBold;
            text.Children.Add(_liveStep);
            _liveTitle = new TextBlock
            {
                FontFamily = Res<FontFamily>("UIHeadFont"),
                FontSize = 19,
                FontWeight = FontWeights.SemiBold,
                Foreground = Res<Brush>("UI.Text"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 4)
            };
            text.Children.Add(_liveTitle);
            _liveText = MakeSmall("", 13);
            _liveText.TextWrapping = TextWrapping.Wrap;
            text.Children.Add(_liveText);
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);

            _livePanel = new Border
            {
                Background = Res<Brush>("UI.KeyBg"),
                BorderBrush = Res<Brush>("UI.Box"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(18, 14, 18, 14),
                Margin = new Thickness(14, 4, 14, 10),
                Child = grid,
                Visibility = Visibility.Collapsed
            };
            return _livePanel;
        }

        private void ShowLive(LiveMode mode, string step, string title, string text, string? count = null)
        {
            if (_livePanel == null || _liveRing == null || _liveCount == null) return;
            _livePanel.Visibility = Visibility.Visible;
            _liveStep!.Text = step;
            _liveStep.Visibility = string.IsNullOrEmpty(step) ? Visibility.Collapsed : Visibility.Visible;
            _liveTitle!.Text = title;
            _liveText!.Text = text;

            string shown = count ?? mode switch
            {
                LiveMode.Waiting => "…",
                LiveMode.Done => "✓",
                LiveMode.Problem => "!",
                _ => ""
            };
            _liveCount.FontSize = shown.Length > 2 ? 18 : 34;
            if (_liveCount.Text != shown)
            {
                _liveCount.Text = shown;
                // Pop the new number in
                var pop = new DoubleAnimation(1.35, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut } };
                Timeline.SetDesiredFrameRate(pop, 30);
                var scale = (ScaleTransform)_liveCount.RenderTransform;
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
            }

            switch (mode)
            {
                case LiveMode.Recording:
                    _liveRing.Stroke = new SolidColorBrush(Color.FromRgb(0xFF, 0x4D, 0x5E));
                    _liveCount.Foreground = _liveRing.Stroke;
                    break;
                case LiveMode.Done:
                    StopLiveRing(full: true);
                    _liveRing.Stroke = new SolidColorBrush(Color.FromRgb(0x3D, 0xDC, 0x84));
                    _liveCount.Foreground = _liveRing.Stroke;
                    break;
                case LiveMode.Problem:
                    StopLiveRing(full: true);
                    _liveRing.Stroke = new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x3B));
                    _liveCount.Foreground = _liveRing.Stroke;
                    break;
                case LiveMode.Waiting:
                    StopLiveRing(full: true);
                    _liveRing.SetResourceReference(Shape.StrokeProperty, "ThemeColor");
                    _liveCount.Foreground = Res<Brush>("UI.Text");
                    var breathe = new DoubleAnimation(0.25, 1, TimeSpan.FromSeconds(0.9)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
                    Timeline.SetDesiredFrameRate(breathe, 30);
                    _liveRing.BeginAnimation(OpacityProperty, breathe);
                    break;
                default:
                    _liveRing.SetResourceReference(Shape.StrokeProperty, "ThemeColor");
                    _liveCount.Foreground = Res<Brush>("UI.Text");
                    break;
            }
        }

        /// <summary>The ring empties over the given time (countdown or recording).</summary>
        private void StartLiveRing(double seconds, bool accent)
        {
            if (_liveRing == null) return;
            _liveRing.BeginAnimation(OpacityProperty, null);
            _liveRing.Opacity = 1;
            double circumference = Math.PI * (LiveRingSize - LiveRingThickness) / LiveRingThickness;
            _liveRing.StrokeDashArray = new DoubleCollection { circumference, circumference * 2 };
            var drain = new DoubleAnimation(0, circumference, TimeSpan.FromSeconds(seconds));
            Timeline.SetDesiredFrameRate(drain, 30);
            _liveRing.BeginAnimation(Shape.StrokeDashOffsetProperty, drain);
        }

        private void StopLiveRing(bool full)
        {
            if (_liveRing == null) return;
            _liveRing.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
            _liveRing.BeginAnimation(OpacityProperty, null);
            _liveRing.Opacity = 1;
            _liveRing.StrokeDashOffset = 0;
            if (full) _liveRing.StrokeDashArray = null;
        }

        #endregion

        private void AnalyzeRecordings()
        {
            if (_layoutText == null) return;
            if (RecordSteps.Any(s => !_captures.ContainsKey(s.Step)))
            {
                int left = RecordSteps.Count(s => !_captures.ContainsKey(s.Step));
                _layoutText.Text = $"{left} action{(left == 1 ? "" : "s")} still to record.";
                _layout = null;
                UpdateSketchPreview();
                return;
            }

            var result = MouseReportAnalyzer.Analyze(_captures);
            _layout = result.Problems.Count == 0 ? result.Layout : null;
            var lines = new List<string>();
            if (result.Layout != null) lines.Add(result.Layout.Describe() + ".");
            lines.AddRange(result.Problems.Select(p => "Problem: " + p));
            lines.AddRange(result.Notes);
            if (_layout != null) lines.Add("Looks good. Make your sketch below.");
            if (_layout != null && !_recordingAll && _recordCts == null)
                _sketchBoard?.SetState(BoardState.Done, "Your mouse is recorded", _layout.Describe());
            _layoutText.Text = string.Join("\n", lines);
            UpdateSketchPreview();
        }

        private void UpdateSketchPreview()
        {
            if (_sketchPreview == null) return;
            _sketchPreview.Text = CurrentSketch()?.Replace("\n", Environment.NewLine)
                                  ?? "// The sketch appears here once your mouse is recorded.";
        }

        /// <summary>Switches Whales' device type to match the sketch and connects to the board.</summary>
        private void UseSketchInWhales(bool navigate = true)
        {
            string method = SketchUsesRawHid ? "Arduino (Raw HID)" : "Arduino";
            SelectMouseMethodQuietly(method);

            if (SketchUsesRawHid)
                ConnectArduinoHidDevice(showMessageIfMissing: true, RawHidBoard.Leonardo); // the board may still be restarting; Reconnect retries
            else if (SketchPort is string port)
                ConnectPort(port);
            UpdateHidStatus();
            UpdateStatus();

            if (navigate) ShowPage("Device");
        }

        #region Set it all up

        /// <summary>Uploads the report logger, records the mouse, then uploads the pass-through sketch and connects,
        /// without needing a click in between: the mouse in the shield doesn't move the cursor while the logger runs.
        /// If recording is stopped or doesn't work out, the basic sketch goes on so the mouse works again.</summary>
        private async Task AutoSetupAsync()
        {
            if (_autoSetupRunning || _recordCts != null) return;
            if (_arduinoSetupRunning) { OfferArduinoTools(leonardo: true, then: null); return; }   // shows the setup that's running
            if (!ArduinoUploader.IsAvailable)
            {
                // Set up the Arduino tools first, then carry on with this
                _loggerStatus!.Text = "No Arduino tools found yet: set them up in the window.";
                OfferArduinoTools(leonardo: true, then: () => _ = AutoSetupAsync());
                return;
            }
            string? port = await FindBoardPortForSetupAsync();
            if (port == null)
            {
                _loggerStatus!.Text = "Couldn't find the Leonardo on any COM port. Plug the board in (its own USB port, not the shield's) " +
                                      "and press Refresh ports. If it still isn't found, pick its port at the top yourself: it's the one " +
                                      "that disappears from the list when you unplug the board.";
                return;
            }

            // Set it all up reads the mouse over the COM port (the report logger talks over it) and ends with the Raw HID
            // sketch: Whales then moves the mouse over Raw HID, with no COM port to hold open
            bool wasCom = !SketchUsesRawHid;
            const string control = "Raw HID";
            if (MessageBox.Show(
                    $"Set up the Arduino Leonardo on {port}?\n\n" +
                    "1. Installs anything the Arduino tools are missing (the first time), then uploads the report logger.\n" +
                    "2. When Whales asks, move your mouse to the USB Host Shield (unplug it from the PC) and move it or click once. " +
                    $"Then follow the {CountdownSeconds}-second countdowns on screen. Nothing needs clicking, and the mouse stays in the shield.\n" +
                    $"3. Uploads your pass-through sketch, controlled over {control} (the \"Arduino (Raw HID)\" device type, no COM port needed), " +
                    "and connects Whales. Your mouse then moves the cursor through the board.\n\n" +
                    (wasCom ? "Step 5 is set to COM port: Set it all up switches it to Raw HID. You can still make a COM port sketch in step 5 afterwards.\n\n" : "") +
                    "This replaces the sketch on the board. Press Esc to stop: before the logger goes on, nothing on the board changes; " +
                    "after that, Whales puts a basic sketch on so your mouse works again.",
                    "Sketch builder", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            if (_sketchPortDropdown != null) SelectDropdownValue(_sketchPortDropdown, port);
            if (wasCom && _sketchControlDropdown != null) SelectDropdownValue(_sketchControlDropdown, ControlRawHid);

            _autoSetupRunning = true;
            _setupCts = new CancellationTokenSource();
            try
            {
                SetRecordAllEnabled(false);

                // 1a. While the mouse is still in the PC: install anything missing and compile the basic sketch (the
                // fallback if something goes wrong later), so nothing can be missing once the mouse is in the shield
                ShowLive(LiveMode.Waiting, "Step 1 of 3", "Getting the Arduino tools ready",
                    "Checking the libraries and compiling. The first time this installs what's missing, which can take a few minutes. Esc stops.");
                ScrollLivePanelIntoView();
                string basic = SketchTemplates.Basic(SketchUsesRawHid);
                var ready = await ArduinoUploader.CompileAsync(
                    ArduinoUploader.Save(SketchUsesRawHid ? "whales_mouse_basic_rawhid" : "whales_mouse_basic_com", basic), basic, uploadPort: null,
                    line => { _loggerStatus!.Text = line; if (_liveText != null) _liveText.Text = line; }, _setupCts.Token);
                if (!ready.Success)
                {
                    _loggerStatus!.Text = ready.Cancelled ? "Stopped." : "Not ready: " + LastErrorLines(ready.Output);
                    ShowLive(LiveMode.Problem, "", ready.Cancelled ? "Stopped" : "The Arduino tools aren't ready",
                        (ready.Cancelled ? "" : LastErrorLines(ready.Output) + " ") + "Nothing on the board changed, and your mouse can stay in the PC.");
                    return;
                }
                _setupCts.Dispose();
                _setupCts = null;   // from here on Esc stops the recording, which puts the basic sketch on

                // 1b. Report logger (Record everything is off while uploading; it doubles as Stop while recording)
                ShowLive(LiveMode.Waiting, "Step 1 of 3", "Uploading the report logger", "Compiling and uploading. This takes up to a minute.");
                if (!await UploadSketchAsync("whales_report_logger", SketchTemplates.ReportLogger, _loggerStatus!, afterUpload: null, confirm: false))
                {
                    ShowLive(LiveMode.Problem, "", "Couldn't upload the report logger", _loggerStatus!.Text + " The sketch already on the board is still there.");
                    return;
                }

                // 2. Record (again with R if it doesn't work out)
                while (true)
                {
                    // Every try starts clean: nothing left over from an earlier try (or another mouse), and a fresh read
                    // of the board on the port it has now (a replugged board leaves the old port handle dead)
                    ResetRecordings();
                    StopReading();
                    SetRecordAllEnabled(true);
                    var outcome = await StartReadingWithRetryAsync() ? await RecordEverythingAsync() : RecordOutcome.NotReading;
                    if (outcome == RecordOutcome.Good) break;
                    if (outcome == RecordOutcome.ShieldFailed) return;   // the basic sketch needs the shield too: the advice stays on screen
                    if (outcome == RecordOutcome.Stopped || outcome == RecordOutcome.NotReading)
                    {
                        await RestoreMouseAsync(outcome == RecordOutcome.Stopped ? "Stopped" : "Couldn't read the board");
                        return;
                    }

                    // Didn't work out: R records again, Enter (or waiting) puts the basic sketch on
                    SetRecordAllEnabled(false);
                    var key = await AskKeyAsync(_liveTitle?.Text ?? "Recording didn't work out",
                        "Press R to record everything again, or Enter to put a basic sketch on so your mouse works again.", seconds: 30);
                    if (key != Key.R)
                    {
                        await RestoreMouseAsync("Recording didn't work out");
                        return;
                    }
                }

                // 3. The pass-through sketch
                SetRecordAllEnabled(false);
                ShowLive(LiveMode.Waiting, "Step 3 of 3", "Uploading your sketch", $"Your mouse's own layout, controlled over {control}. Up to a minute.");
                ScrollLivePanelIntoView();
                if (!await UploadSketchAsync(CurrentSketchName, CurrentSketch()!, _sketchStatus!, afterUpload: null, confirm: false))
                {
                    await RestoreMouseAsync("Couldn't upload your sketch");
                    return;
                }
                if (await ConnectAfterUploadAsync())
                    ShowLive(LiveMode.Done, "", "All set",
                        $"Keep your mouse in the shield: it moves the cursor through the board now, and Whales is connected over {control}. " +
                        "Use \"Send test move\" on the Device page to check.");
                else
                    ShowLive(LiveMode.Problem, "", "Your sketch is on the board, but Whales isn't connected to it yet",
                        "Keep your mouse in the shield: it moves the cursor through the board. On the Device page, press Reconnect in the " +
                        "Arduino (Raw HID) row to let Whales move it too.");
            }
            finally
            {
                _autoSetupRunning = false;
                _keyChoice = null;
                _setupCts?.Dispose();
                _setupCts = null;
                SetRecordAllEnabled(true);
            }
        }

        /// <summary>The Leonardo's COM port for Set it all up, on whatever COM number it has: a board Windows lists as an
        /// Arduino Leonardo or compatible (the chosen one if it's one of them), else the port the user picked themselves if
        /// it's plugged in. Null when there's no telling: never a guess like COM1 or a Bluetooth port.</summary>
        private async Task<string?> FindBoardPortForSetupAsync()
        {
            RefreshSketchPorts();
            var present = SerialPort.GetPortNames();
            var arduinos = await Task.Run(() => ArduinoUploader.FindArduinoPorts(fresh: true));
            string? chosen = SketchPort;
            if (chosen != null && arduinos.Contains(chosen)) return chosen;
            if (arduinos.Count > 0) return arduinos[0];
            // Only a port the user picked (the dropdown can show the first port as a placeholder; that isn't saved)
            string? picked = Dictionary.dropdownState["Sketch Board Port"]?.ToString();
            return !string.IsNullOrEmpty(picked) && picked == chosen && present.Contains(picked) ? picked : null;
        }

        private void SetRecordAllEnabled(bool enabled)
        {
            if (_recordAllButton != null) _recordAllButton.IsEnabled = enabled;
            foreach (var b in _recordButtons) b.IsEnabled = enabled && _recordCts == null;
        }

        /// <summary>Puts the basic any-mouse sketch on so the mouse works again, and connects Whales to it.</summary>
        private async Task RestoreMouseAsync(string why)
        {
            SetRecordAllEnabled(false);
            ShowLive(LiveMode.Waiting, "", why + ": putting a basic sketch on",
                "So your mouse works again. It handles any mouse without recording. Record again any time with \"Set it all up\".");
            ScrollLivePanelIntoView();
            var (uploaded, connected) = await UploadBasicSketchAsync(confirm: false);
            if (uploaded)
                ShowLive(connected ? LiveMode.Done : LiveMode.Problem, "", "Your mouse works again (basic sketch)",
                    (connected ? "The basic sketch is on the board and Whales is connected. "
                               : "The basic sketch is on the board, but Whales isn't connected to it yet: press " +
                                 (SketchUsesRawHid ? "Reconnect in the Arduino (Raw HID) row" : "Connect next to the board's port") + " on the Device page. ") +
                    "Press \"Set it all up\" to record your mouse for the full version.");
            else
                ShowLive(LiveMode.Problem, "", "Couldn't upload the basic sketch",
                    (_loggerStatus?.Text ?? "") + " Plug your mouse into the PC to click, then press \"Basic sketch\" in step 1.");
        }

        private async Task BasicSketchButtonAsync()
        {
            var (uploaded, connected) = await UploadBasicSketchAsync(confirm: true);
            if (uploaded && !connected)
                _loggerStatus!.Text += " Whales isn't connected to it yet: press Connect (COM port) or Reconnect (Raw HID) on the Device page.";
        }

        /// <summary>Uploads the basic pass-through sketch (no recording needed), controlled like step 5 says.</summary>
        private async Task<(bool Uploaded, bool Connected)> UploadBasicSketchAsync(bool confirm)
        {
            bool rawHid = SketchUsesRawHid;
            string name = rawHid ? "whales_mouse_basic_rawhid" : "whales_mouse_basic_com";
            if (!await UploadSketchAsync(name, SketchTemplates.Basic(rawHid), _loggerStatus!, afterUpload: null, confirm)) return (false, false);
            return (true, await ConnectAfterUploadAsync());
        }

        /// <summary>After an upload: switches Whales' device type to match the sketch and connects to the board once
        /// its sketch has started, trying again for a while (quietly: the mouse may be in the shield, so no message
        /// boxes). True when it's connected.</summary>
        private async Task<bool> ConnectAfterUploadAsync()
        {
            bool rawHid = SketchUsesRawHid;
            SelectMouseMethodQuietly(rawHid ? "Arduino (Raw HID)" : "Arduino");
            await Task.Delay(1500);   // let the sketch start
            var until = DateTime.UtcNow.AddSeconds(20);
            bool connected = false;
            while (!connected)
            {
                if (rawHid)
                {
                    connected = ConnectArduinoHidDevice(showMessageIfMissing: false, RawHidBoard.Leonardo);
                }
                else
                {
                    RefreshSketchPorts();
                    string? port = SketchPort is string p && SerialPort.GetPortNames().Contains(p)
                        ? p : (await ArduinoUploader.FindBoardPortsAsync(fresh: true)).FirstOrDefault();
                    if (port != null)
                    {
                        if (connectedPort != port) ConnectPort(port, quiet: true);
                        connected = connectedPort == port;
                    }
                }
                if (connected || DateTime.UtcNow > until) break;
                await Task.Delay(700);
            }
            UpdateHidStatus();
            UpdateStatus();
            return connected;
        }

        /// <summary>Starts reading the board; right after an upload its port can take a while to come back (the first
        /// time a sketch runs on a PC, Windows sets the board up as a new device).</summary>
        private async Task<bool> StartReadingWithRetryAsync()
        {
            var until = DateTime.UtcNow.AddSeconds(30);
            while (_capture == null && DateTime.UtcNow < until)
            {
                RefreshSketchPorts();
                string? port = SketchPort is string p && SerialPort.GetPortNames().Contains(p)
                    ? p : (await ArduinoUploader.FindBoardPortsAsync(fresh: true)).FirstOrDefault();
                if (port != null)
                {
                    if (_sketchPortDropdown != null && SketchPort != port) SelectDropdownValue(_sketchPortDropdown, port);
                    ToggleReading();
                }
                if (_capture == null) await Task.Delay(700);
            }
            return _capture != null;
        }

        /// <summary>Forgets every recording (each Set it all up try records the mouse from scratch).</summary>
        private void ResetRecordings()
        {
            _captures.Clear();
            _layout = null;
            lock (_captureLock) _lastReports.Clear();
            foreach (var status in _stepStatus.Values) status.Text = "Not recorded";
            AnalyzeRecordings();
        }

        /// <summary>True, and says so, while Set it all up is using the board (another upload or reading would take its
        /// port in the middle of it).</summary>
        private bool SetupHasBoard(TextBlock? status)
        {
            if (!_autoSetupRunning) return false;
            if (status != null) status.Text = "Set it all up is using the board right now. Wait for it to finish (Esc stops a recording).";
            return true;
        }

        /// <summary>Shows a question in the panel and waits for R / Enter / Esc; Enter when the time runs out.</summary>
        private async Task<Key> AskKeyAsync(string title, string text, int seconds)
        {
            var choice = new TaskCompletionSource<Key>();
            _keyChoice = choice;
            try
            {
                StartLiveRing(seconds, accent: true);
                for (int left = seconds; left > 0 && !choice.Task.IsCompleted; left--)
                {
                    ShowLive(LiveMode.Countdown, "Your choice", title, text, left.ToString());
                    await Task.WhenAny(choice.Task, Task.Delay(1000));
                }
                return choice.Task.IsCompleted ? choice.Task.Result : Key.Enter;
            }
            finally
            {
                _keyChoice = null;
            }
        }

        #endregion

        /// <summary>The error lines of the Arduino tools' output (or its last lines), for the window.</summary>
        private static string LastErrorLines(string output)
        {
            var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            // The lines that say what went wrong with the board or its port first (avrdude's don't contain "error"),
            // then the error lines
            string[] cause = { "can't open", "busy", "denied", "not responding", "No upload port", "Couldn't find a Board", "port reset", "not in sync", "fatal error" };
            var causes = lines.Where(l => cause.Any(c => l.Contains(c, StringComparison.OrdinalIgnoreCase))).Distinct().Take(2).ToList();
            var errors = lines.Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase) && !causes.Contains(l)).Take(3 - causes.Count);
            var shown = causes.Concat(errors).ToList();
            return string.Join(" | ", shown.Count > 0 ? shown : lines.TakeLast(3));
        }

        /// <summary>Null when the port can be opened, else why not (another program has it, or it's gone). Whales' own
        /// connections are closed just before, and Windows can take a moment to let go of a port.</summary>
        private static async Task<string?> PortInUseAsync(string port, bool justClosed)
        {
            if (justClosed) await Task.Delay(400);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // 115200 baud and no DTR: opening it doesn't reset the board or start the logger
                    using var probe = new SerialPort(port, 115200) { DtrEnable = false, RtsEnable = false };
                    probe.Open();
                    probe.Close();
                    return null;
                }
                catch (UnauthorizedAccessException)
                {
                    if (attempt >= 5)
                        return $"{port} is in use by another program, so nothing can be uploaded to the board. Close the Arduino IDE's " +
                               "Serial Monitor, another copy of Whales, or any other program using the board, then try again.";
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
                {
                    if (attempt >= 5) return $"Couldn't open {port}: {ex.Message} Unplug the board, plug it back in and press Refresh ports.";
                }
                await Task.Delay(300);
            }
        }

        /// <summary>A failed upload in plain words, with the Arduino tools' own error lines.</summary>
        private static string ExplainUploadFailure(string output, string port)
        {
            string details = LastErrorLines(output);
            bool Has(params string[] parts) => parts.Any(p => output.Contains(p, StringComparison.OrdinalIgnoreCase));
            if (Has("Access is denied", "Permission denied", "busy"))
                return $"{port} was in use by another program (the Arduino IDE's Serial Monitor, another copy of Whales?). Close it and try again. ({details})";
            if (Has("No upload port", "cannot find the file specified", "Couldn't find a Board on the selected port", "No device found on",
                    "programmer is not responding", "cannot perform port reset", "Board at " + port + " is not available", "not in sync",
                    "butterfly_recv", "can't open device"))
                return $"The board on {port} didn't switch to upload mode. Check that {port} is the Leonardo (it's the port that disappears when " +
                       "you unplug the board). If it is, press the Leonardo's reset button twice quickly right after the upload starts. " +
                       $"({details})";
            return details;
        }

        /// <summary>The report logger said the USB Host Shield's chip didn't answer.</summary>
        private sealed class ShieldNotStartedException : Exception { }

        private void DisposeSketchBuilder()
        {
            _recordCts?.Cancel();
            StopReading();
        }

        #endregion
    }
}
