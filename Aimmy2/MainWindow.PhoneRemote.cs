using Class;
using Newtonsoft.Json.Linq;
using Other;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Visuality;
using Whales2.AILogic;
using Whales2.Class;
using Whales2.Other;
using Whales2.Other.PhoneRemote;
using Whales2.Theme;
using Whales2.UILibrary;
using BadgeMode = Whales2.UILibrary.StepOverlay.BadgeMode;

namespace Whales2
{
    /// <summary>
    /// The phone remote (Settings → Phone remote): a page on the home network that shows Whales' live status and lets a
    /// paired phone switch aim assist, pick and load a model or a config and move the Quick tune sliders. The server
    /// (Other/PhoneRemote) runs on its own threads; this file publishes the status from the UI thread and runs the
    /// phone's commands on it, through the same paths as the window's own controls.
    /// </summary>
    public partial class MainWindow
    {
        private PhoneRemoteServer? _phoneRemote;
        // The status JSON phones read, rebuilt with the header chips every 500 ms while the remote is on
        private string _phoneRemoteStatus = "{}";
        private string? _phoneRemoteError;
        private TextBlock? _phoneRemoteLine;
        private StepOverlay? _pairUi;
        private StepOverlay PairUi => _pairUi ??= new StepOverlay(this, () => (Panel)Content);
        private readonly List<PerfSample> _remotePerf = new();

        /// <summary>The Quick tune sliders a phone may move: key, label, unit and step.</summary>
        private static readonly (string Key, string Label, string Unit, double Step)[] RemoteSliders =
        {
            ("Mouse Sensitivity (+/-)", "Sensitivity", "", 0.01),
            ("FOV Size", "FOV size", "px", 1),
            ("AI Minimum Confidence", "Minimum confidence", "%", 1),
        };

        #region Start and stop

        /// <summary>Starts the server (toggle on). False, with the reason in the Settings card, when it couldn't listen.</summary>
        private bool StartPhoneRemote()
        {
            if (_phoneRemote?.IsRunning == true) return true;

            var server = new PhoneRemoteServer
            {
                StatusJson = () => Volatile.Read(ref _phoneRemoteStatus),
                HandleCommand = HandleRemoteCommandAsync,
                // Keeps the GPU readings coming while a phone shows them
                StatusRequested = () => GpuMonitor.Demand()
            };
            if (!server.Start(PhoneRemoteSettings.Port, out string? error))
            {
                _phoneRemoteError = $"Couldn't start the phone remote: {error}.";
                UpdatePhoneRemoteLine();
                return false;
            }

            // A port taken just this once isn't saved: the next start tries the usual one again, so the phone's address
            // (and its pairing, which the browser keeps per address and port) keeps working
            _phoneRemote = server;
            _phoneRemoteError = null;
            UpdateStatus();
            return true;
        }

        private void StopPhoneRemote()
        {
            _phoneRemote?.Stop();
            _phoneRemote = null;
            Volatile.Write(ref _phoneRemoteStatus, "{}");
            if (_pairUi?.IsOpen == true) _pairUi.Close();
            UpdatePhoneRemoteLine();
        }

        /// <summary>Toggle_Action for "Phone Remote".</summary>
        private void ApplyPhoneRemoteToggle()
        {
            if (!Dictionary.toggleState["Phone Remote"])
            {
                StopPhoneRemote();
                return;
            }
            if (StartPhoneRemote()) return;

            // Couldn't listen: leave the switch off, with the reason under it
            Dictionary.toggleState["Phone Remote"] = false;
            if (toggleInstances.TryGetValue("Phone Remote", out var toggle))
                UpdateToggleUI(toggle, false);
            // Hide Pair a phone and New PIN again (the click handler does this when the switch is clicked)
            if (_pagesBuilt) RefreshConditionalRows();
            new NoticeBar(_phoneRemoteError ?? "Couldn't start the phone remote.", 6000).Show();
        }

        #endregion

        #region Status for phones

        /// <summary>Called at the end of UpdateStatus (UI thread). Builds the snapshot phones read.</summary>
        private void PublishRemoteStatus(double fps, bool running, bool hasModel, string modelName, bool aimOn)
        {
            var server = _phoneRemote;
            if (server?.IsRunning != true) return;

            var gpu = GpuMonitor.Latest;
            bool gpuFresh = gpu != null && DateTime.UtcNow - gpu.TimeUtc < TimeSpan.FromSeconds(5);

            var sliders = new List<object>();
            foreach (var (key, label, unit, step) in RemoteSliders)
            {
                if (!_sliders.TryGetValue(key, out var slider)) continue;
                sliders.Add(new
                {
                    key, label, unit, step,
                    value = slider.Slider.Value,
                    min = slider.Slider.Minimum,
                    max = slider.Slider.Maximum
                });
            }

            var models = _modelMenu?.ModelListBoxControl.Items.Cast<object>()
                .Select(i => Path.GetFileNameWithoutExtension(i?.ToString() ?? ""))
                .Where(n => n.Length > 0)
                .ToList() ?? new List<string>();

            var configs = _modelMenu?.ConfigsListBoxControl.Items.Cast<object>()
                .Select(i => Path.GetFileNameWithoutExtension(i?.ToString() ?? ""))
                .Where(n => n.Length > 0)
                .ToList() ?? new List<string>();

            string config = Dictionary.lastLoadedConfig is { Length: > 0 } c && c != "N/A" ? Path.GetFileNameWithoutExtension(c) : "Default";

            var snapshot = new
            {
                aim = aimOn,
                hasModel,
                running,
                loading = FileManager.CurrentlyLoadingModel,
                aiming = IsAimingNow(running, aimOn),
                status = StatusText.Text,
                fps = Math.Round(fps),
                modelMs = running ? RecentModelMs() : null,
                engine = ProviderText.Text,
                model = modelName,
                config,
                board = new { name = SelectedMovementMethod, connected = DeviceConnected },
                gpu = gpuFresh ? new
                {
                    name = gpu!.Name,
                    temp = gpu.TemperatureC is double t ? Math.Round(t) : (double?)null,
                    load = gpu.LoadPercent is double l ? Math.Round(l) : (double?)null
                } : null,
                sliders,
                models,
                configs
            };
            Volatile.Write(ref _phoneRemoteStatus, JsonSerializer.Serialize(snapshot));
            UpdatePhoneRemoteLine();
        }

        /// <summary>The average model time over the last second of aiming frames, in ms (null when none).</summary>
        private double? RecentModelMs()
        {
            _remotePerf.Clear();
            PerfHistory.Frames.CopySince(Stopwatch.GetTimestamp() - Stopwatch.Frequency, _remotePerf);
            double sum = 0;
            int count = 0;
            foreach (var sample in _remotePerf)
            {
                if (sample.PreviewOnly) continue;
                sum += sample.InferenceMs;
                count++;
            }
            return count > 0 ? Math.Round(sum / count, 1) : null;
        }

        private void UpdatePhoneRemoteLine()
        {
            if (_phoneRemoteLine == null) return;
            var server = _phoneRemote;
            if (server?.IsRunning != true)
            {
                _phoneRemoteLine.Text = _phoneRemoteError ?? "";
                return;
            }

            var address = PhoneRemoteServer.LocalAddresses().FirstOrDefault();
            int phones = server.PhonesConnected;
            string where = address != null ? $"On at http://{address}:{server.Port}" : $"On, port {server.Port} (no network found)";
            _phoneRemoteLine.Text = $"{where} · {(phones == 0 ? "no phone connected" : phones == 1 ? "1 phone connected" : $"{phones} phones connected")}";
        }

        #endregion

        #region Commands from phones

        private readonly record struct RemoteCommand(string Action, bool? On, string? Name, string? Key, double? Value);

        /// <summary>Server thread: reads the command, then runs it on the UI thread (5 s at most).</summary>
        private async Task<RemoteReply> HandleRemoteCommandAsync(JsonElement json, CancellationToken ct)
        {
            // Copy what the command needs now: the JSON belongs to the request and is gone once it's answered
            var command = new RemoteCommand(
                json.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "",
                json.TryGetProperty("on", out var on) && on.ValueKind is JsonValueKind.True or JsonValueKind.False ? on.GetBoolean() : null,
                json.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null,
                json.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String ? key.GetString() : null,
                json.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double v) ? v : null);

            var operation = Dispatcher.InvokeAsync(() => RunRemoteCommand(command), DispatcherPriority.Normal);
            try
            {
                return await operation.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The window is busy (a dialog, a long load): don't run it later, when nobody waits for it
                operation.Abort();
                throw;
            }
        }

        /// <summary>UI thread. Runs one phone command the way the window's own controls would.</summary>
        private RemoteReply RunRemoteCommand(RemoteCommand command)
        {
            if (_phoneRemote?.IsRunning != true || (_fileManager?.IsValueCreated == true && fileManager.InQuittingState))
                return new RemoteReply(false, "Whales is closing");

            switch (command.Action)
            {
                case "aim":
                    return command.On is bool turnOn ? RemoteSetAim(turnOn) : new RemoteReply(false, "Say on or off");

                case "load-model":
                    return RemoteLoadModel(command.Name);

                case "load-config":
                    return RemoteLoadConfig(command.Name);

                case "set":
                    return RemoteSetSlider(command.Key, command.Value);

                default:
                    return new RemoteReply(false, "Unknown command");
            }
        }

        private RemoteReply RemoteSetAim(bool turnOn)
        {
            if (Dictionary.toggleState["Aim Assist"] == turnOn)
                return new RemoteReply(true, turnOn ? "Aim assist is already on" : "Aim assist is already off");
            if (turnOn && !HasModel)
                return new RemoteReply(false, "Load a model first");

            // Same as the aim assist toggle hotkey, minus its notice card (which the model could see)
            Dictionary.toggleState["Aim Assist"] = turnOn;
            if (uiManager.T_AimAligner != null)
                UpdateToggleUI(uiManager.T_AimAligner, turnOn);
            UpdateStatus();
            AnnounceHotkey("Aim assist", turnOn ? "ON" : "OFF",
                turnOn ? HotkeyIndicator.OnColor : HotkeyIndicator.OffColor, turnOn ? HotkeyTone.On : HotkeyTone.Off);
            return new RemoteReply(true, turnOn ? "Aim assist on" : "Aim assist off");
        }

        private RemoteReply RemoteLoadModel(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return new RemoteReply(false, "Pick a model");
            var list = _modelMenu?.ModelListBoxControl;
            if (list == null || list.Items.Count == 0)
                return new RemoteReply(false, "No models in bin\\models");

            // Only a model that's in the library, matched by its exact name (never a path from the phone)
            int index = -1;
            for (int i = 0; i < list.Items.Count; i++)
            {
                if (string.Equals(Path.GetFileNameWithoutExtension(list.Items[i]?.ToString() ?? ""), name, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }
            if (index < 0)
                return new RemoteReply(false, $"There's no model called {name}");

            string file = list.Items[index]!.ToString()!;
            string shown = Path.GetFileNameWithoutExtension(file);
            bool sameFile = string.Equals(Dictionary.lastLoadedModel, file, StringComparison.OrdinalIgnoreCase);
            if (sameFile && FileManager.CurrentlyLoadingModel)
                return new RemoteReply(true, $"{shown} is loading");
            if (sameFile && FileManager.AIManager?.IsRunning == true)
                return new RemoteReply(true, $"{shown} is already loaded");
            if (FileManager.CurrentlyLoadingModel)
                return new RemoteReply(false, "A model is still loading");

            // A model whose load failed keeps its name, and FileManager skips the model it thinks is loaded: forget it
            // so it loads again. Selecting the row that's already selected changes nothing, so clear it first
            // (FileManager ignores "no selection").
            if (sameFile) Dictionary.lastLoadedModel = "N/A";
            if (list.SelectedIndex == index) list.SelectedIndex = -1;
            // Selecting it loads it, exactly like clicking it on the Models page (FileManager marks it loading at once)
            list.SelectedIndex = index;
            if (!string.Equals(Dictionary.lastLoadedModel, file, StringComparison.OrdinalIgnoreCase))
                return new RemoteReply(false, $"Couldn't start loading {shown}");

            AnnounceHotkey("Model", shown, ThemeManager.ThemeColor, HotkeyTone.Neutral);
            UpdateStatus();
            return new RemoteReply(true, $"Loading {shown}");
        }

        private RemoteReply RemoteLoadConfig(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return new RemoteReply(false, "Pick a config");

            // Only a config that's in bin\configs, matched by its exact name (never a path from the phone)
            string? path = SavedConfigFiles().FirstOrDefault(f =>
                string.Equals(Path.GetFileNameWithoutExtension(f), name, StringComparison.OrdinalIgnoreCase));
            if (path == null)
                return new RemoteReply(false, $"There's no config called {name}");

            // LoadJSON rewrites a file it can't read with the current settings (and can show a message box): check first
            try
            {
                if (JToken.Parse(File.ReadAllText(path)) is not JObject)
                    return new RemoteReply(false, $"{name} isn't a config Whales can read");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonReaderException)
            {
                return new RemoteReply(false, $"{name} isn't a config Whales can read");
            }

            try
            {
                // LoadConfig(path, true) without its message boxes, which would block the window and the phone
                SaveDictionary.LoadJSON(Dictionary.sliderSettings, path);
                SaveDictionary.LoadJSON(Dictionary.dropdownState, path);
                LoadAimShapesFromSettings();
                if (_pagesBuilt)
                    ApplyConfigToControls();
            }
            catch (Exception ex)
            {
                LogManager.Log(LogManager.LogLevel.Error, $"Phone remote couldn't load {name}: {ex.Message}");
                return new RemoteReply(false, $"Couldn't load {name}. It may be from an older Whales");
            }

            Dictionary.lastLoadedConfig = Path.GetFileName(path);
            if (_modelMenu != null)
            {
                // The Models page shows what's loaded now; clearing the list's selection lets a click on the row that
                // was selected load that config again
                _modelMenu.SelectedConfigNotifierControl.Content = "Loaded Config: " + Path.GetFileName(path);
                _modelMenu.ConfigsListBoxControl.SelectedIndex = -1;
            }
            UpdateStatus();
            return new RemoteReply(true, $"Loaded {Path.GetFileNameWithoutExtension(path)}");
        }

        private RemoteReply RemoteSetSlider(string? key, double? value)
        {
            var spec = RemoteSliders.FirstOrDefault(s => s.Key == key);
            if (spec.Key == null || !_sliders.TryGetValue(spec.Key, out var slider))
                return new RemoteReply(false, "That setting can't be changed from the phone");
            if (value is not double v || !double.IsFinite(v))
                return new RemoteReply(false, "Send a number");

            int decimals = spec.Step < 1 ? (int)Math.Round(-Math.Log10(spec.Step)) : 0;
            v = Math.Round(Math.Round(v / spec.Step) * spec.Step, decimals);
            v = Math.Clamp(v, slider.Slider.Minimum, slider.Slider.Maximum);

            // Setting the slider updates the settings (its ValueChanged handler, which also respects the FOV value kept
            // behind the scan-size cap), the Quick tune mirror, the FOV ring and the previews
            slider.Slider.Value = v;
            UpdateStatus();

            string shown = slider.Slider.Value.ToString(decimals > 0 ? $"F{decimals}" : "F0");
            string unit = spec.Unit switch { "" => "", "%" => "%", _ => " " + spec.Unit };
            return new RemoteReply(true, $"{spec.Label} {shown}{unit}");
        }

        #endregion

        #region Settings card and pairing

        /// <summary>The Settings card. Pairing details only show in the pairing card, never on the page itself.</summary>
        private CardBuilder BuildPhoneRemoteCard()
        {
            _phoneRemoteLine = MakeSmall("");
            _phoneRemoteLine.TextWrapping = TextWrapping.Wrap;
            _phoneRemoteLine.Margin = new Thickness(14, 0, 14, 6);

            var card = new CardBuilder(this, "Phone remote", "Control Whales from your phone's browser on the same Wi-Fi")
                .AddToggle("Phone Remote", "Phone remote",
                    "Your phone shows live status (FPS, model, engine, board, GPU) and can switch aim assist, pick and load a model or a config, and move the Quick tune sliders. Off: nothing listens on your network")
                .AddElement(_phoneRemoteLine, when: () => IsOn("Phone Remote") || _phoneRemoteError != null)
                .AddAction("Pair a phone", "Shows a code to scan with your phone's camera, or an address and PIN to type",
                    OpenPhonePairing, when: () => IsOn("Phone Remote"))
                .AddAction("New PIN", "Makes a new PIN and pairing code. Every paired phone has to pair again",
                    RenewPhonePairing, when: () => IsOn("Phone Remote"));
            UpdatePhoneRemoteLine();
            return card;
        }

        private void RenewPhonePairing()
        {
            PhoneRemoteSettings.Renew();
            if (_pairUi?.IsShown == true)
                OpenPhonePairing();
            else
                new NoticeBar("New PIN made. Paired phones have to pair again (Settings → Phone remote → Pair a phone).", 5000).Show();
        }

        private void OpenPhonePairing()
        {
            var server = _phoneRemote;
            if (server?.IsRunning != true) return;

            // Typing the PIN on a phone works for a while after this card opens
            PhoneRemoteSettings.OpenPairing();

            var ui = PairUi;
            ui.Show();
            ui.SetBadge("QR", BadgeMode.Info);
            ui.Title = "Pair a phone";
            ui.ClearRows();
            ui.SetBar(null);
            ui.Footer = "";

            var addresses = PhoneRemoteServer.LocalAddresses();
            if (addresses.Count == 0)
            {
                ui.Text = "This PC isn't connected to a network a phone can reach. Connect it to your Wi-Fi or router, then try again.";
                ui.SetExtra(null);
                ui.SetNote("", null);
                ui.SetButtons(("Try again", true, OpenPhonePairing), ("Close", false, () => PairUi.Close()));
                return;
            }

            string url = $"http://{addresses[0]}:{server.Port}/";
            ui.Text = "Scan this code with your phone's camera and open the link. Your phone has to be on the same Wi-Fi as this PC. " +
                      "It stays paired: next time, just open the page again (add it to your home screen to keep it one tap away; " +
                      "on an iPhone the home-screen icon asks for the PIN once).";

            var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            var qr = QrImage(url + "#k=" + PhoneRemoteSettings.Token);
            if (qr != null) panel.Children.Add(qr);
            var manual = MakeSmall($"Or open {url} on your phone and enter PIN {PhoneRemoteSettings.Pin} " +
                                   $"(works for {PhoneRemoteSettings.PairingWindow.TotalMinutes:0} minutes after opening this card)", 13);
            manual.TextWrapping = TextWrapping.Wrap;
            manual.TextAlignment = TextAlignment.Center;
            manual.Margin = new Thickness(0, 10, 0, 0);
            panel.Children.Add(manual);
            if (addresses.Count > 1)
            {
                var others = MakeSmall("Other addresses of this PC: " + string.Join(", ", addresses.Skip(1).Select(a => $"http://{a}:{server.Port}")), 11);
                others.TextWrapping = TextWrapping.Wrap;
                others.TextAlignment = TextAlignment.Center;
                others.Margin = new Thickness(0, 4, 0, 0);
                panel.Children.Add(others);
            }
            ui.SetExtra(panel);

            ui.SetNote("If the page doesn't open, Windows Firewall may be blocking Whales: allow it on Private networks. " +
                       "Anyone who scans this code can control Whales, so don't show it on stream.", null);
            ui.SetButtons(("Done", true, () => PairUi.Close()), ("New PIN", false, RenewPhonePairing));
        }

        /// <summary>The QR code for <paramref name="text"/>, black on white with its quiet zone, drawn with sharp pixels.</summary>
        private static Image? QrImage(string text)
        {
            try
            {
                bool[,] modules = QrCode.Encode(text);
                const int quiet = 4;
                int size = modules.GetLength(0), side = size + 2 * quiet;
                var pixels = new byte[side * side];
                Array.Fill(pixels, (byte)255);
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++)
                        if (modules[y, x]) pixels[(y + quiet) * side + x + quiet] = 0;

                var bitmap = BitmapSource.Create(side, side, 96, 96, PixelFormats.Gray8, null, pixels, side);
                bitmap.Freeze();
                var image = new Image { Source = bitmap, Width = 232, Height = 232, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
                return image;
            }
            catch (ArgumentException ex)
            {
                LogManager.Log(LogManager.LogLevel.Error, $"Couldn't draw the pairing code: {ex.Message}");
                return null;
            }
        }

        #endregion
    }
}
