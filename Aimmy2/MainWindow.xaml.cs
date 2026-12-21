using Whales2.Class;
using Whales2.Controls;
using Whales2.MouseMovementLibraries.HidDeviceSupport;
using Whales2.Other;
using Whales2.Theme;
using Whales2.UILibrary;
using WhalesWPF.Class;
using Class;
using InputLogic;
using Other;
using System.IO;
using System.IO.Ports;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using UILibrary;
using Visuality;

namespace Whales2
{
    public partial class MainWindow : Window
    {
        #region Managers and Windows

        // Core managers (lazy-loaded)
        private readonly Lazy<InputBindingManager> _bindingManager = new(() => new InputBindingManager());
        private static readonly Lazy<GithubManager> _githubManager = new(() => new GithubManager());
        private readonly Lazy<UI> _uiManager = new(() => new UI());
        private Lazy<FileManager>? _fileManager;

        // Windows
        private static readonly Lazy<FOV> _fovWindow = new(() =>
        {
            var window = new FOV();
            // Force immediate reposition to current display
            window.ForceReposition();
            return window;
        });

        private static readonly Lazy<DetectedPlayerWindow> _dpWindow = new(() =>
        {
            var window = new DetectedPlayerWindow();
            // Force immediate reposition to current display
            window.ForceReposition();
            return window;
        });

        // Public accessors
        internal InputBindingManager bindingManager => _bindingManager.Value;
        internal FileManager fileManager => _fileManager?.Value ?? throw new InvalidOperationException("FileManager not initialized");
        public static FOV FOVWindow => _fovWindow.Value;
        public static DetectedPlayerWindow DPWindow => _dpWindow.Value;
        public static GithubManager githubManager => _githubManager.Value;
        public UI uiManager => _uiManager.Value;

        #endregion

        #region UI State

        internal Dictionary<string, AToggle> toggleInstances = new();
        public double ActualFOV { get; set; } = 640;

        private string? connectedPort;
        private DispatcherTimer? comPortTimer;
        private DispatcherTimer? _statusTimer;
        private bool _windowsReady;

        private static readonly Brush StatusIdleBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x8D, 0x99, 0xA3)));
        private static readonly Brush StatusReadyBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xE6, 0xB4, 0x50)));

        private static Brush Frozen(Brush brush)
        {
            brush.Freeze();
            return brush;
        }

        #endregion

        #region Initialization

        public MainWindow()
        {
            InitializeComponent();
            FitToScreen();
            var randomizer = new WindowRandomizer();
            randomizer.Randomize();
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetCursorPos(out ScreenPoint point);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(ScreenPoint point, uint flags);

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        private struct ScreenPoint { public int X, Y; }
        private struct ScreenRect { public int Left, Top, Right, Bottom; }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int Size;
            public ScreenRect Monitor, Work;
            public uint Flags;
        }

        /// <summary>
        /// The window opens at its full size (room for three columns) only where the screen has room for it: on the
        /// monitor under the mouse (where Windows opens it), centred in that monitor's work area.
        /// </summary>
        private void FitToScreen()
        {
            Rect area = SystemParameters.WorkArea;
            if (GetCursorPos(out var cursor))
            {
                var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };
                IntPtr monitor = MonitorFromPoint(cursor, 2 /* MONITOR_DEFAULTTONEAREST */);
                if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
                {
                    double scaleX = WinAPICaller.scalingFactorX > 0 ? WinAPICaller.scalingFactorX : 1;
                    double scaleY = WinAPICaller.scalingFactorY > 0 ? WinAPICaller.scalingFactorY : 1;
                    area = new Rect(info.Work.Left / scaleX, info.Work.Top / scaleY,
                        (info.Work.Right - info.Work.Left) / scaleX, (info.Work.Bottom - info.Work.Top) / scaleY);
                }
            }
            if (area.Width <= 0 || area.Height <= 0) return;
            Width = Math.Max(MinWidth, Math.Min(Width, area.Width - 32));
            Height = Math.Max(MinHeight, Math.Min(Height, area.Height - 32));
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
            Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                SaveDictionary.EnsureDirectoriesExist();

                // The CUDA and TensorRT checks read a few MB of some NVIDIA DLLs the first time (which CUDA build they are):
                // that happens here, off the UI thread, so the checks the window makes below are only file lookups
                if (!AppInfo.IsDirectML)
                    await Task.Run(() =>
                    {
                        try { Whales2.Other.CudaSetup.Check(); Whales2.Other.TensorRtSetup.Check(); } catch { }
                    });

                // Before any model loads: put installed CUDA / cuDNN on this process's PATH if Windows can't find them
                PrepareCudaOnStart();

                // The model list must exist before FileManager starts (it fills the list and may load the last model)
                _modelMenu = new ModelMenuControl();
                _modelMenu.Initialize(this);
                InitializeFileManager(_modelMenu);

                // Load saved settings before any control reads them
                await LoadConfigurationsAsync();

                BuildPages();
                ShowPage("Home", animate: false);

                StartCOMPortsUpdater();
                StartStatusUpdater();
                // Only nag about a missing HID board when it is the selected device
                string? movementMethod = Dictionary.dropdownState["Mouse Movement Method"]?.ToString();
                ConnectHidDevice(showMessageIfMissing: movementMethod == "RP2350");
                if (movementMethod is "Arduino (Raw HID)" or "RP2350 (Raw HID)")
                    ConnectArduinoHidDevice(showMessageIfMissing: true);
                UpdateHidStatus(); // the Device page was built before these connected

                await InitializeApplicationAsync();
                _windowsReady = true;
                ApplyFovStyle();

                UpdateAboutSpecs();
                ThemeManager.LoadMediaSettings();

                if (Dictionary.toggleState["Check For Updates On Start"])
                    _ = CheckForUpdatesOnStartAsync();
                _ = UpdaterOnStartAsync();   // the "Update ready" chip, and what's new after an update

                // The Engine chip opens the CUDA setup (and shows its progress while it runs hidden); in the
                // DirectML build it says what the model runs on
                EngineChip.Cursor = Cursors.Hand;
                SetUpEngineChipTooltip();   // engine, graphics card and the live GPU readout
                EngineChip.MouseLeftButtonDown += (_, e) => { e.Handled = true; OpenCudaSetup(); };
                _ = CudaSetupOnStartAsync();
            }
            catch (Exception ex)
            {
                ShowError($"Error during startup: {ex.Message}", ex);
            }
        }

        /// <summary>Looks for a newer release a few seconds after start; only speaks up when there is one.</summary>
        private async Task CheckForUpdatesOnStartAsync()
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3));
                await CheckForUpdatesAsync(quiet: true);
            }
            catch (Exception ex)
            {
                LogManager.Log(LogManager.LogLevel.Warning, $"Update check on start failed: {ex.Message}");
            }
        }

        /// <summary>Tries to open the RP2350 HID mouse. Returns true when it is connected.</summary>
        internal bool ConnectHidDevice(bool showMessageIfMissing)
        {
            var device = new HidMouseDevice();
            // Quiet: when the RP2350 is the selected device, the message below says it's missing
            if (!device.Connect(showNotices: false))
            {
                if (showMessageIfMissing)
                    MessageBox.Show("RP2350 HID Device not found. Please ensure it is plugged in.");
                return false;
            }

            MouseManager.HidDevice?.Dispose();
            MouseManager.HidDevice = device;
            return true;
        }

        /// <summary>Switches the device type without the dropdown's own connect: for callers that connect to the board
        /// themselves right after (and want their own messages).</summary>
        internal void SelectMouseMethodQuietly(string method)
        {
            if (uiManager.D_MouseMovementMethod == null) return;
            bool was = _suppressDropdownSideEffects;
            _suppressDropdownSideEffects = true;
            try { SelectDropdownValue(uiManager.D_MouseMovementMethod, method); }
            finally { _suppressDropdownSideEffects = was; }
        }

        /// <summary>Opens the Raw HID channel of a board running Whales' Raw HID firmware: an Arduino Leonardo for the
        /// "Arduino (Raw HID)" device type, an RP2350 for "RP2350 (Raw HID)". board: which one (default: the one the
        /// selected device type means). Returns true when it is connected.</summary>
        internal bool ConnectArduinoHidDevice(bool showMessageIfMissing, RawHidBoard? board = null)
        {
            RawHidBoard wanted = board ?? RawHidBoardForMethod ?? RawHidBoard.Leonardo;
            string method = wanted == RawHidBoard.Rp2350 ? "RP2350 (Raw HID)" : "Arduino (Raw HID)";
            var current = MouseManager.ArduinoHid;
            if (current?.IsConnected == true && current.Board == wanted) return true;

            var device = new ArduinoHidDevice();
            if (!device.Connect(showNotices: false, prefer: wanted, only: true))
            {
                // A connection to the other board must not keep taking this device type's moves
                if (current != null && current.Board != wanted)
                {
                    current.Dispose();
                    MouseManager.ArduinoHid = null;
                }
                if (showMessageIfMissing)
                    MessageBox.Show(
                        (device.LastError ?? $"{method} not found.") + "\n\n" +
                        "Once the Raw HID firmware is on the board and it's plugged in, press Reconnect on the Device page.",
                        method);
                return false;
            }
            new NoticeBar($"{method} connected.", 4000).Show();

            MouseManager.ArduinoHid?.Dispose();
            MouseManager.ArduinoHid = device;
            return true;
        }

        private void InitializeFileManager(ModelMenuControl modelMenu)
        {
            if (_fileManager != null) return;

            _fileManager = new Lazy<FileManager>(() => new FileManager(
                modelMenu.ModelListBoxControl,
                modelMenu.SelectedModelNotifierControl,
                modelMenu.ConfigsListBoxControl,
                modelMenu.SelectedConfigNotifierControl));

            try
            {
                _ = _fileManager.Value;
            }
            catch (Exception ex)
            {
                LogManager.Log(LogManager.LogLevel.Error, $"File manager failed to start: {ex.Message}");
            }
        }

        private async Task InitializeApplicationAsync()
        {
            CheckRunningFromTemp();

            // Initialize DisplayManager FIRST before anything else that depends on display info
            DisplayManager.Initialize();
            // The Device page's display list was built before the displays were known (it showed "No displays detected")
            uiManager.DisplaySelector?.RefreshDisplays();
            // The scan square is capped to the display: now that it's known, cap the FOV sliders with its real size
            if (_pagesBuilt) ApplyScanSize();

            // Now that DisplayManager is initialized, we can create windows
            InitializeWindows();

            EnsureRequiredFiles();

            SetupKeybindings();
            ConfigurePropertyChangers();
            ApplyInitialSettings();
            ListenForKeybinds();

            // Subscribe to display changes after everything is initialized
            DisplayManager.DisplayChanged += OnDisplayChanged;
            await Task.CompletedTask;
        }

        private void OnDisplayChanged(object? sender, DisplayChangedEventArgs e)
        {
            // Force update all windows to new display
            DisplayManager.ForceUpdateWindows();

            Dispatcher.BeginInvoke(() =>
            {
                Dictionary.sliderSettings["SelectedDisplay"] = e.DisplayIndex;
                if (_pagesBuilt) ApplyScanSize();   // a smaller or bigger display changes how big the scan square can be
                LogManager.Log(LogManager.LogLevel.Info, $"AI focus switched to Display {e.DisplayIndex + 1} ({e.Bounds.Width}x{e.Bounds.Height})", true);
            });
        }

        private void CheckRunningFromTemp()
        {
            if (Directory.GetCurrentDirectory().Contains("Temp"))
            {
                MessageBox.Show(
                    "Hi, it is made aware that you are running Whales without extracting it from the zip file. " +
                    "Please extract Whales from the zip file or Whales will not be able to run properly.\n\nThank you.",
                    "Whales V2");
            }
        }

        private void InitializeWindows()
        {
            // Create windows but don't show them yet
            var fov = FOVWindow;  // This triggers lazy initialization
            var dpw = DPWindow;   // This triggers lazy initialization

            // Ensure they're positioned on the current display
            fov.ForceReposition();
            dpw.ForceReposition();

            // Set references in Dictionary
            Dictionary.DetectedPlayerOverlay = dpw;
            Dictionary.FOVWindow = fov;
        }

        private void EnsureRequiredFiles()
        {
            var labelsPath = "bin\\labels\\labels.txt";
            var labelsDir = Path.GetDirectoryName(labelsPath);

            if (!string.IsNullOrEmpty(labelsDir) && !Directory.Exists(labelsDir))
                Directory.CreateDirectory(labelsDir);

            if (!File.Exists(labelsPath))
                File.WriteAllText(labelsPath, "Enemy");
        }

        private async Task LoadConfigurationsAsync()
        {
            await Task.Run(() =>
            {
                var configs = new[]
                {
                    (Dictionary.minimizeState, "bin\\minimize.cfg"),
                    (Dictionary.bindingSettings, "bin\\binding.cfg"),
                    (Dictionary.colorState, "bin\\colors.cfg"),
                    (Dictionary.filelocationState, "bin\\filelocations.cfg"),
                    (Dictionary.dropdownState, "bin\\dropdown.cfg"),
                    (Dictionary.toggleState, "bin\\toggles.cfg")
                };

                foreach (var (dict, path) in configs)
                    SaveDictionary.LoadJSON(dict, path);
            });

            // These might show notifications, so run them on the UI thread
            LoadConfig();
            ApplyThemeColorFromConfig();
        }

        private void ApplyThemeColorFromConfig()
        {
            if (!Dictionary.colorState.TryGetValue("Theme Color", out var themeColor)) return;

            var colorString = themeColor?.ToString();
            if (string.IsNullOrEmpty(colorString)) return;

            try
            {
                ThemeManager.SetThemeColor(colorString);
            }
            catch
            {
                // Keep the default colour if the saved one is invalid
            }
        }

        private void SetupKeybindings()
        {
            var keybinds = new[]
            {
                "Aim Keybind", "Second Aim Keybind", "Dynamic FOV Keybind",
                "Emergency Stop Keybind", "Model Switch Keybind"
            };

            foreach (var keybind in keybinds)
                bindingManager.SetupDefault(keybind, Dictionary.bindingSettings[keybind].ToString());
        }

        private void ConfigurePropertyChangers()
        {
            PropertyChanger.ReceiveNewConfig = LoadConfig;
        }

        private void ApplyInitialSettings()
        {
            // FOV settings
            ActualFOV = Convert.ToDouble(Dictionary.sliderSettings["FOV Size"]);
            PropertyChanger.PostNewFOVSize(ActualFOV);
            PropertyChanger.PostColor((Color)ColorConverter.ConvertFromString(Dictionary.colorState["FOV Color"].ToString()));

            // Detected player window settings
            var dpSettings = new[]
            {
                ("Detected Player Color", (Action<object>)(c => PropertyChanger.PostDPColor((Color)c))),
                ("AI Confidence Font Size", (Action<object>)(s => PropertyChanger.PostDPFontSize((int)(double)s))),
                ("Corner Radius", (Action<object>)(r => PropertyChanger.PostDPWCornerRadius((int)(double)r))),
                ("Border Thickness", (Action<object>)(t => PropertyChanger.PostDPWBorderThickness((double)t))),
                ("Opacity", (Action<object>)(o => PropertyChanger.PostDPWOpacity((double)o)))
            };

            foreach (var (key, action) in dpSettings)
            {
                if (key.Contains("Color"))
                    action(ColorConverter.ConvertFromString(Dictionary.colorState[key].ToString()));
                else
                    action(Convert.ToDouble(Dictionary.sliderSettings[key]));
            }

            // Overlays that were left on last session
            if (Dictionary.toggleState["FOV"]) Toggle_Action("FOV");
            if (Dictionary.toggleState["Show Detected Player"]) Toggle_Action("Show Detected Player");
            if (Dictionary.toggleState["UI TopMost"]) Toggle_Action("UI TopMost");
            if (Dictionary.toggleState["StreamGuard"]) Toggle_Action("StreamGuard");
            if (Dictionary.toggleState["Phone Remote"]) Toggle_Action("Phone Remote");
            if (Dictionary.toggleState["Custom Crosshair"]) Toggle_Action("Custom Crosshair");
            if (Dictionary.toggleState["Game Profiles"]) Toggle_Action("Game Profiles");
            if (Dictionary.toggleState["Radar Overlay"]) Toggle_Action("Radar Overlay");
            if (Dictionary.toggleState["Audio Radar"]) Toggle_Action("Audio Radar");
            // The saved smoothing switch and amount were previously only applied after touching them
            MouseManager.IsEMASmoothingEnabled = Dictionary.toggleState["EMA Smoothening"];
            if (Dictionary.sliderSettings.TryGetValue("EMA Smoothening", out var ema))
                MouseManager.smoothingFactor = Convert.ToDouble(ema);
        }

        private void UpdateAboutSpecs()
        {
            if (_aboutMenu == null) return;

            _aboutMenu.AboutSpecsControl.Content = "Loading system specs...";

            Task.Run(() =>
            {
                string specs;
                try
                {
                    specs = $"{GetProcessorName()} • {GetVideoControllerName()} • {GetFormattedMemorySize()}GB RAM";
                }
                catch
                {
                    specs = "System specs unavailable";
                }
                Dispatcher.Invoke(() => _aboutMenu.AboutSpecsControl.Content = specs);
            });
        }

        private void ShowError(string message, Exception ex)
        {
            MessageBox.Show($"{message}\n\nStack trace: {ex.StackTrace}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        #endregion

        #region COM Ports

        private void StartCOMPortsUpdater()
        {
            comPortTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            comPortTimer.Tick += (s, e) => UpdateCOMPortsTextBlock();
            comPortTimer.Start();
            UpdateCOMPortsTextBlock();
        }

        private void UpdateCOMPortsTextBlock()
        {
            string[] ports = SerialPort.GetPortNames();

            UpdatePortChip(ports);
            UpdateDevicePortList(ports);

            if (COMPortsTextBlock == null) return;
            if (PortPopup != null && PortPopup.IsOpen) return;

            COMPortsTextBlock.Inlines.Clear();

            if (ports.Length == 0)
            {
                COMPortsTextBlock.Inlines.Add(new Run("No COM ports detected.\nPlug in your Arduino and try again.")
                {
                    Foreground = (Brush)FindResource("UI.TextDim")
                });
                return;
            }

            foreach (var port in ports)
            {
                bool connected = port == connectedPort;
                var link = new Hyperlink(new Run(connected ? $"{port}   (connected)" : port))
                {
                    TextDecorations = null,
                    FontWeight = connected ? FontWeights.Bold : FontWeights.Normal,
                    ToolTip = connected ? $"Connected to {port}" : $"Click to connect to {port}"
                };

                if (connected)
                    link.SetResourceReference(TextElement.ForegroundProperty, "ThemeColor");
                else
                    link.Foreground = (Brush)FindResource("UI.Text");

                link.Click += (_, _) =>
                {
                    ConnectPort(port);
                    if (PortPopup != null) PortPopup.IsOpen = false;
                };

                COMPortsTextBlock.Inlines.Add(link);
                COMPortsTextBlock.Inlines.Add(new LineBreak());
            }
        }

        /// <summary>Opens the Arduino on the given COM port and refreshes every port display. Quiet: no error
        /// message when it fails (for retries, e.g. while a board restarts after an upload).</summary>
        internal void ConnectPort(string port, bool quiet = false)
        {
            // InitArduino shows its own error message when the port can't be opened
            connectedPort = MouseManager.InitArduino(port, showErrors: !quiet) ? port : null;

            if (PortPopup?.IsOpen == true) PortPopup.IsOpen = false;
            UpdateCOMPortsTextBlock();
            UpdateStatus();
        }

        internal void DisconnectPort()
        {
            MouseManager.CloseArduino();
            connectedPort = null;
            UpdateCOMPortsTextBlock();
            UpdateStatus();
        }

        private void UpdatePortChip(string[] ports)
        {
            if (PortChipValue == null || PortDot == null) return;

            // HID boards don't use a COM port: show the selected board's status instead
            if (_pagesBuilt && (UsesRawHid || UsesRp2350))
            {
                bool hidConnected = DeviceConnected;
                string chip = UsesRp2350 ? "RP2350" : RawHidBoardForMethod == RawHidBoard.Rp2350 ? "RP2350 Raw HID" : "Raw HID";
                PortChipValue.Text = chip + (hidConnected ? "" : " not found");
                PortChipValue.SetResourceReference(TextBlock.ForegroundProperty, hidConnected ? "ThemeColor" : "UI.Text");
                PortDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, hidConnected ? "ThemeColor" : "UI.TextDim");
                return;
            }

            if (!string.IsNullOrEmpty(connectedPort) && Array.IndexOf(ports, connectedPort) >= 0)
            {
                PortChipValue.Text = connectedPort;
                PortChipValue.SetResourceReference(TextBlock.ForegroundProperty, "ThemeColor");
                PortDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ThemeColor");
            }
            else
            {
                // The connected board went away (unplugged, or restarting): let go of its port too
                if (connectedPort != null) MouseManager.CloseArduino();
                connectedPort = null;
                PortChipValue.Text = ports.Length == 0 ? "No ports" : "Click to connect";
                PortChipValue.SetResourceReference(TextBlock.ForegroundProperty, "UI.Text");
                PortDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "UI.TextDim");
            }
        }

        private void PortChip_Click(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;

            // HID boards are managed on the Device page (no COM port list)
            if (_pagesBuilt && (UsesRawHid || UsesRp2350))
            {
                if (PortPopup != null) PortPopup.IsOpen = false;
                ShowPage("Device");
                return;
            }

            if (PortPopup == null) return;

            bool shouldOpen = !PortPopup.IsOpen;
            PortPopup.IsOpen = false;

            if (shouldOpen)
            {
                UpdateCOMPortsTextBlock();
                Dispatcher.BeginInvoke(new Action(() => PortPopup.IsOpen = true), DispatcherPriority.Input);
            }
        }

        #endregion

        #region Window Events

        private void DragArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                DragMove();
        }

        private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (PortPopup == null || !PortPopup.IsOpen) return;

            try
            {
                var hit = e.OriginalSource as DependencyObject;
                while (hit != null)
                {
                    if (hit == PortChip || hit == PortPopup.Child) return;

                    DependencyObject? parent = null;
                    if (hit is Visual || hit is System.Windows.Media.Media3D.Visual3D)
                        parent = VisualTreeHelper.GetParent(hit);

                    if (parent == null)
                    {
                        if (hit is FrameworkElement fe) parent = fe.Parent ?? fe.TemplatedParent;
                        else if (hit is FrameworkContentElement fce) parent = fce.Parent ?? fce.TemplatedParent;
                    }

                    if (parent == null || parent == hit) break;
                    hit = parent;
                }
                PortPopup.IsOpen = false;
            }
            catch
            {
                PortPopup.IsOpen = false;
            }
        }

        private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void Exit_Click(object sender, RoutedEventArgs e) => Application.Current.Shutdown();

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_fileManager?.IsValueCreated == true)
                fileManager.InQuittingState = true;

            // First, so no phone command or game switch lands while Whales shuts down
            StopPhoneRemote();
            StopGameProfiles();
            DisableAllFeatures();
            CloseWindows();
            HotkeyIndicator.CloseIndicator();
            CloseCrosshair();
            CloseRadar();
            DisposePages();

            // Release any held button and close the HID boards
            MouseManager.ArduinoHid?.Dispose();
            MouseManager.HidDevice?.Dispose();

            SaveAllConfigurations();
            FileManager.AIManager?.Dispose();
            GpuMonitor.Stop();

            DisplayManager.DisplayChanged -= OnDisplayChanged;
            DisplayManager.Dispose();

            // "Install when I close Whales": after the settings are saved, before Whales exits
            InstallStagedUpdateOnExit();

            Application.Current.Shutdown();
        }

        private void DisableAllFeatures()
        {
            foreach (var feature in new[] { "Aim Assist", "FOV", "Show Detected Player" })
                Dictionary.toggleState[feature] = false;
        }

        private void CloseWindows()
        {
            FOVWindow.Close();
            DPWindow.Close();
        }

        private void SaveAllConfigurations()
        {
            Dictionary.colorState["Theme Color"] = ThemeManager.GetThemeColorHex();

            SaveDictionary.WriteJSON(Dictionary.sliderSettings
                .Concat(Dictionary.dropdownState)
                .GroupBy(kvp => kvp.Key)
                .ToDictionary(g => g.Key, g => g.First().Value));
            SaveDictionary.WriteJSON(Dictionary.minimizeState, "bin\\minimize.cfg");
            SaveDictionary.WriteJSON(Dictionary.bindingSettings, "bin\\binding.cfg");
            SaveDictionary.WriteJSON(Dictionary.dropdownState, "bin\\dropdown.cfg");
            SaveDictionary.WriteJSON(Dictionary.colorState, "bin\\colors.cfg");
            SaveDictionary.WriteJSON(Dictionary.filelocationState, "bin\\filelocations.cfg");
            SaveDictionary.WriteJSON(Dictionary.toggleState, "bin\\toggles.cfg");
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // Never steal keys from text input or from an in-progress keybind capture
            if (Keyboard.FocusedElement is TextBoxBase or PasswordBox) return;
            if (bindingManager.IsCapturingBinding) return;

            var modifiers = Keyboard.Modifiers;
            if (e.Key == Key.Tab && modifiers.HasFlag(ModifierKeys.Control))
            {
                CyclePage(modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
                e.Handled = true;
            }
        }

        #endregion

        #region Status

        private void StartStatusUpdater()
        {
            _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _statusTimer.Tick += (_, _) => UpdateStatus();
            _statusTimer.Start();
            UpdateStatus();
        }

        /// <summary>True while aim assist is on and the aim key is held (or always tracking), with the model running.</summary>
        private static bool IsAimingNow(bool running, bool aimOn) =>
            running && aimOn && (Dictionary.toggleState["Constant AI Tracking"]
                                 || InputBindingManager.IsHoldingBinding("Aim Keybind")
                                 || InputBindingManager.IsHoldingBinding("Second Aim Keybind"));

        /// <summary>The FPS as the header chip, the Home tile and the live view show it: text, sub-label and tooltip.</summary>
        internal readonly record struct FpsReading(string Text, string Sub, string Tip);

        /// <summary>
        /// Detection frames per second while aiming. When only Home's live view runs, its paced rate (about 15 checks a
        /// second on purpose) isn't the detection speed, so no number: unless the model can't even keep up with that pace
        /// (on the CPU, say), when that rate is the model's top speed and is shown.
        /// </summary>
        private FpsReading ReadFps(Whales2.AILogic.AIManager? ai, bool aimOn)
        {
            double fps = ai?.CurrentFps ?? 0;
            double live = ai?.CurrentLiveViewFps ?? 0;
            if (fps > 0)
                return new(Math.Round(fps).ToString(), "frames per second",
                    "New screen frames the model checked per second while aiming. It can't go above the game's own frame rate or your monitor's refresh rate (0 while idle)");
            if (live > 0 && live < 0.85 * Whales2.AILogic.AIManager.LiveViewTargetFps)
                return new(Math.Round(live).ToString(), "the model's top speed",
                    $"The model can't keep up even with the live view's {Math.Round(Whales2.AILogic.AIManager.LiveViewTargetFps)} checks a second: about {Math.Round(live)} a second is its top speed here. The Engine chip says what it runs on.");
            if (live > 0)
                return new("–", "live view only · aim to measure",
                    $"Only the live view is running: it checks about {Math.Round(Whales2.AILogic.AIManager.LiveViewTargetFps)} frames a second on purpose, so that isn't your detection speed. Aim (in a game) to see it.");
            bool aiming = IsAimingNow(ai?.IsRunning == true, aimOn);
            return new("0", aiming ? "waiting for the screen to change" : "frames per second",
                aiming ? "0 because the screen isn't changing: the model only checks new frames. In a game this shows your detection rate."
                       : "New screen frames the model checked per second while aiming. It can't go above the game's own frame rate or your monitor's refresh rate (0 while idle)");
        }

        /// <summary>Refreshes the header chips, the sidebar aim card and the Home page.</summary>
        internal void UpdateStatus()
        {
            var aiManager = FileManager.AIManager;
            var fps = aiManager?.CurrentFps ?? 0;
            var reading = ReadFps(aiManager, Dictionary.toggleState["Aim Assist"]);
            FpsText.Text = reading.Text;
            FpsChip.ToolTip = reading.Tip;
            if (fps > 0)
                FpsText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeColor");
            else
                FpsText.Foreground = (Brush)FindResource("UI.TextDim");

            bool running = aiManager?.IsRunning == true;
            // Only building a TensorRT engine is "Optimizing" (minutes, first load only); a saved engine just loads
            ProviderText.Text = _cudaSetupRunning ? $"Setup {Math.Floor(_cudaOverall * 100)}%"
                : running ? (Whales2.AILogic.AIManager.PartlyOnCpu ? $"{Whales2.AILogic.AIManager.ExecutionProvider} · part CPU" : Whales2.AILogic.AIManager.ExecutionProvider)
                : FileManager.CurrentlyLoadingModel && Whales2.AILogic.AIManager.LoadStage is { } loadStage
                    ? (loadStage.StartsWith("Optimizing", StringComparison.Ordinal) ? "Optimizing" : "Loading")
                    : "N/A";
            // The CPU (or a model partly on it) is many times slower than the graphics card: never let it look normal
            bool slowEngine = !_cudaSetupRunning && running &&
                (Whales2.AILogic.AIManager.ExecutionProvider == "CPU" || Whales2.AILogic.AIManager.PartlyOnCpu);
            if (slowEngine) ProviderText.Foreground = SlowEngineBrush;
            else ProviderText.ClearValue(TextBlock.ForegroundProperty);
            UpdateEngineChipTooltip();
            if (running && Whales2.AILogic.AIManager.CpuFallback != Whales2.AILogic.CpuFallbackKind.None)
                OfferCpuFallbackFix();

            var model = Dictionary.lastLoadedModel;
            bool hasModel = !string.IsNullOrEmpty(model) && model != "N/A";
            bool aimOn = Dictionary.toggleState["Aim Assist"];
            var modelName = hasModel ? Path.GetFileNameWithoutExtension(model) : "";

            if (!hasModel)
            {
                StatusText.Text = "No model loaded";
                StatusDot.Fill = StatusIdleBrush;
            }
            else if (!running)
            {
                bool loading = FileManager.CurrentlyLoadingModel;
                string stage = _benchmarkRunning ? "Benchmarking" : Whales2.AILogic.AIManager.LoadStage ?? "Loading";
                StatusText.Text = $"{(loading ? stage : "Load failed")} · {modelName}";
                StatusDot.Fill = loading ? StatusReadyBrush : StatusIdleBrush;
            }
            else
            {
                StatusText.Text = $"{(aimOn ? "Active" : "Ready")} · {modelName}";
                if (aimOn)
                    StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ThemeColor");
                else
                    StatusDot.Fill = StatusReadyBrush;
            }
            StatusText.ToolTip = StatusText.Text;

            _sidebarAimSwitch?.Set(aimOn);
            UpdateHomePage(reading, running, hasModel, modelName, aimOn);
            UpdateWhaleStatus(hasModel, running, aimOn);
            PublishRemoteStatus(fps, running, hasModel, modelName, aimOn);
        }

        #endregion

        #region Toggle Actions

        internal void Toggle_Action(string title)
        {
            switch (title)
            {
                case "FOV":
                    FOVWindow.Visibility = GetToggleVisibility(title);
                    if (Dictionary.toggleState[title])
                        FOVWindow.ForceReposition();
                    break;

                case "Show Detected Player":
                    ShowHideDPWindow();
                    DPWindow.DetectedPlayerFocus.Visibility = GetToggleVisibility(title, true);
                    if (Dictionary.toggleState[title])
                        DPWindow.ForceReposition();
                    break;

                case "Show AI Confidence":
                    DPWindow.DetectedPlayerConfidence.Visibility = GetToggleVisibility(title, true);
                    break;

                case "UI TopMost":
                    Topmost = Dictionary.toggleState[title];
                    break;

                case "StreamGuard":
                    StreamGuardManager.ApplyStreamGuardToAllWindows(Dictionary.toggleState[title]);
                    break;

                case "EMA Smoothening":
                    MouseManager.IsEMASmoothingEnabled = Dictionary.toggleState[title];
                    break;

                case "Phone Remote":
                    ApplyPhoneRemoteToggle();
                    break;

                case "Custom Crosshair":
                case "Crosshair Hide While Aiming":
                    ApplyCrosshairToggle();
                    break;

                case "Game Profiles":
                    ApplyGameProfilesToggle();
                    break;

                case "Audio Radar":
                    ApplyRadarListening();
                    break;

                case "Radar Overlay":
                    UpdateRadarOverlay(switchedOn: true);
                    break;

                case "Radar Popout On Top":
                    if (_radarPopout != null) _radarPopout.Topmost = IsOn("Radar Popout On Top");
                    break;

                case "Radar Sweep":
                case "Radar Labels":
                case "Radar Trails":
                    ApplyRadarStyle();
                    break;

                case "Radar Ignore Centered":
                    UpdateRadarSettings();
                    break;
            }
        }

        private Visibility GetToggleVisibility(string title, bool collapsed = false) =>
            Dictionary.toggleState[title]
                ? Visibility.Visible
                : (collapsed ? Visibility.Collapsed : Visibility.Hidden);

        private static void ShowHideDPWindow()
        {
            if (Dictionary.toggleState["Show Detected Player"])
            {
                DPWindow.Show();
                DPWindow.ForceReposition();
            }
            else
            {
                DPWindow.Hide();
            }
        }

        #endregion

        #region UI Helper Methods

        public void UpdateToggleUI(AToggle toggle, bool isEnabled)
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                if (isEnabled)
                    toggle.EnableSwitch();
                else
                    toggle.DisableSwitch();
            });
        }

        public ComboBoxItem AddDropdownItem(ADropdown dropdown, string title)
        {
            var dropdownitem = new ComboBoxItem
            {
                Content = title,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0, 0, 0)),
                FontFamily = TryFindResource("UIFont") as FontFamily
            };

            dropdownitem.Selected += (s, e) =>
            {
                Dictionary.dropdownState[dropdown.DictionaryKey] = title;
            };

            dropdown.DropdownBox.Items.Add(dropdownitem);
            return dropdownitem;
        }

        #endregion

        #region Keybind Handling

        private void ListenForKeybinds()
        {
            bindingManager.OnBindingPressed += HandleKeybindPressed;
            bindingManager.OnBindingReleased += HandleKeybindReleased;
        }

        private void HandleKeybindPressed(string bindingId)
        {
            if (bindingId is "Aim Keybind" or "Second Aim Keybind")
                UpdateCrosshairForAimKey();

            // The zone editor uses Delete and the mouse buttons, which are also default hotkeys
            if (Whales2.AILogic.ExclusionZones.EditorOpen) return;

            switch (bindingId)
            {
                case "Model Switch Keybind": HandleModelSwitch(); break;
                case "Dynamic FOV Keybind": ApplyDynamicFOV(true); break;
                case "Emergency Stop Keybind": HandleEmergencyStop(); break;
            }
        }

        private void HandleKeybindReleased(string bindingId)
        {
            if (bindingId is "Aim Keybind" or "Second Aim Keybind")
                UpdateCrosshairForAimKey();

            if (bindingId == "Dynamic FOV Keybind")
                ApplyDynamicFOV(false);
        }

        private void HandleModelSwitch()
        {
            if (!Dictionary.toggleState["Enable Model Switch Keybind"] || FileManager.CurrentlyLoadingModel)
                return;

            var modelListBox = _modelMenu.ModelListBoxControl;
            modelListBox.SelectedIndex = (modelListBox.SelectedIndex >= 0 &&
                modelListBox.SelectedIndex < modelListBox.Items.Count - 1)
                ? modelListBox.SelectedIndex + 1
                : 0;

            if (modelListBox.SelectedItem?.ToString() is { Length: > 0 } model)
                AnnounceHotkey("Model", System.IO.Path.GetFileNameWithoutExtension(model), ThemeManager.ThemeColor, HotkeyTone.Neutral);
        }

        /// <summary>The in-game label and tone for a hotkey, as set under Settings → Hotkey notices. False when the label is off.</summary>
        private static bool AnnounceHotkey(string label, string value, Color accent, HotkeyTone tone)
        {
            if (IsOn("Hotkey Sound"))
                HotkeySound.Play(tone);
            if (!IsOn("Show Hotkey Notice"))
                return false;
            HotkeyIndicator.Flash(label, value, accent);
            return true;
        }

        private void ApplyDynamicFOV(bool apply)
        {
            if (!Dictionary.toggleState["Dynamic FOV"])
            {
                FOVWindow.Circle.BeginAnimation(FrameworkElement.WidthProperty, null);
                FOVWindow.Circle.BeginAnimation(FrameworkElement.HeightProperty, null);
                FOVWindow.RectangleShape.BeginAnimation(FrameworkElement.WidthProperty, null);
                FOVWindow.RectangleShape.BeginAnimation(FrameworkElement.HeightProperty, null);

                FOVWindow.UpdateFOVSize(ActualFOV);
                return;
            }
            var targetSize = apply ? Convert.ToDouble(Dictionary.sliderSettings["Dynamic FOV Size"]) : ActualFOV;
            Dictionary.sliderSettings["FOV Size"] = targetSize;
            AnimateFOVSize(targetSize);
        }

        private void AnimateFOVSize(double targetSize)
        {
            var duration = TimeSpan.FromMilliseconds(500);
            Animator.WidthShift(duration, FOVWindow.Circle, FOVWindow.Circle.ActualWidth, targetSize);
            Animator.HeightShift(duration, FOVWindow.Circle, FOVWindow.Circle.ActualHeight, targetSize);
            Animator.WidthShift(duration, FOVWindow.RectangleShape, FOVWindow.RectangleShape.ActualWidth, targetSize);
            Animator.HeightShift(duration, FOVWindow.RectangleShape, FOVWindow.RectangleShape.ActualHeight, targetSize);
        }

        private void HandleEmergencyStop()
        {
            bool newState = !Dictionary.toggleState["Aim Assist"];

            Dictionary.toggleState["Aim Assist"] = newState;

            if (uiManager.T_AimAligner != null)
                UpdateToggleUI(uiManager.T_AimAligner, newState);
            UpdateStatus();

            // The label at the top of the screen replaces the notice card (which the model could see) when it's on
            if (!AnnounceHotkey("Aim assist", newState ? "ON" : "OFF",
                    newState ? HotkeyIndicator.OnColor : HotkeyIndicator.OffColor, newState ? HotkeyTone.On : HotkeyTone.Off))
            {
                new NoticeBar(
                    $"Aim assist {(newState ? "on" : "off")}. Press {KeyName("Emergency Stop Keybind")} to turn it {(newState ? "off" : "on")} again.",
                    4000
                ).Show();
            }
        }

        #endregion

        #region Configuration Management

        private void LoadConfig(string path = "bin\\configs\\Default.cfg", bool loading_from_configlist = false)
        {
            SaveDictionary.LoadJSON(Dictionary.sliderSettings, path);
            SaveDictionary.LoadJSON(Dictionary.dropdownState, path);
            LoadAimShapesFromSettings();

            if (!loading_from_configlist || !_pagesBuilt)
                return;

            try
            {
                ShowSuggestedModelIfSpecified();
                ApplyConfigToControls();
            }
            catch (Exception e)
            {
                MessageBox.Show($"Error loading config, possibly outdated\n{e}");
            }
        }

        private void ShowSuggestedModelIfSpecified()
        {
            if (Dictionary.sliderSettings.TryGetValue("Suggested Model", out var model))
            {
                var suggestedModel = model?.ToString() ?? "N/A";
                if (suggestedModel != "N/A" && !string.IsNullOrEmpty(suggestedModel))
                {
                    MessageBox.Show(
                        $"The creator of this model suggests you use this model:\n{suggestedModel}",
                        "Suggested Model - Whales");
                }
            }
        }

        /// <summary>Pushes the values from a freshly loaded config into every slider and dropdown.</summary>
        private void ApplyConfigToControls()
        {
            // The config's scan size first: it sets how far the FOV sliders go (and shows them, capped to the scan
            // square, keeping the config's FOV)
            ApplyScanSize();
            foreach (var (key, slider) in _sliders)
            {
                if (key is "FOV Size" or "Dynamic FOV Size") continue;
                if (Dictionary.sliderSettings.TryGetValue(key, out var value))
                {
                    slider.Slider.Value = Convert.ToDouble(value);
                    // Keep what the slider took: a config (shared, downloaded or edited by hand) can hold a number
                    // outside the slider's range, which the overlay and the aim code would otherwise use as it is
                    Dictionary.sliderSettings[key] = slider.Slider.Value;
                }
            }

            RestoreDropdowns();
            RefreshConditionalRows();
        }

        /// <summary>Called by AIManager when a fixed-size model forces a different image size.</summary>
        public void UpdateImageSizeDropdown(string newSize)
        {
            if (uiManager.D_ImageSize == null) return;

            _suppressDropdownSideEffects = true;
            try
            {
                SelectDropdownValue(uiManager.D_ImageSize, newSize);
            }
            finally
            {
                _suppressDropdownSideEffects = false;
            }
        }

        #endregion

        #region System Information

        private static string? GetProcessorName() => GetSpecs.GetSpecification("Win32_Processor", "Name");
        private static string? GetVideoControllerName() => GetSpecs.GetSpecification("Win32_VideoController", "Name");
        private static string? GetFormattedMemorySize()
        {
            var totalMemorySize = long.Parse(GetSpecs.GetSpecification("CIM_OperatingSystem", "TotalVisibleMemorySize")!);
            return Math.Round(totalMemorySize / (1024.0 * 1024.0), 0).ToString();
        }

        #endregion
    }

    #region Extension Methods

    internal static class DictionaryExtensions
    {
        public static T GetValueOrDefault<T>(this Dictionary<string, T> dictionary, string key, T defaultValue) =>
            dictionary.TryGetValue(key, out var value) ? value : defaultValue;

        public static T GetValueOrDefault<T>(this Dictionary<string, dynamic> dictionary, string key, T defaultValue)
        {
            if (dictionary.TryGetValue(key, out var value))
            {
                try
                {
                    return (T)Convert.ChangeType(value, typeof(T));
                }
                catch
                {
                    return defaultValue;
                }
            }
            return defaultValue;
        }
    }

    #endregion
}
