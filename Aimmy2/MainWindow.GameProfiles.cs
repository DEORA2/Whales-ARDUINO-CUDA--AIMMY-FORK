using Other;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using UILibrary;
using Visuality;
using Whales2.Class;
using Whales2.Theme;
using Whales2.UILibrary;
using BadgeMode = Whales2.UILibrary.StepOverlay.BadgeMode;

namespace Whales2
{
    /// <summary>
    /// Models → Game profiles: when a listed game's window comes to the front, Whales loads the config and model picked
    /// for it. Whales only asks Windows which window is in front and which program it belongs to; it never opens or reads
    /// the game's process.
    /// </summary>
    public partial class MainWindow
    {
        /// <summary>Game: the program's file name (r5apex.exe). Config and Model: names without the extension, "" = leave as is.</summary>
        private sealed record GameProfile(string Game, string Config, string Model);

        private static readonly string GameProfilesPath = Path.Combine("bin", "gameprofiles.json");
        private const string KeepCurrent = "Don't change";
        // How long a profile's model waits for another model (or a first TensorRT build) to finish loading
        private const double MaxModelWaitSeconds = 600;

        // Lenient: the file may have been edited by hand
        private static readonly JsonSerializerOptions ProfileJsonRead = new()
        {
            PropertyNameCaseInsensitive = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip
        };

        private List<GameProfile>? _gameProfiles;
        private StackPanel? _gameProfileList;
        private StepOverlay? _profileUi;
        private StepOverlay ProfileUi => _profileUi ??= new StepOverlay(this, () => (Panel)Content);

        private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc proc, uint processId, uint threadId, uint flags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hook);

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLongForProfiles(IntPtr hwnd, int index);

        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000, WINEVENT_SKIPOWNPROCESS = 0x0002;
        private const uint GW_OWNER = 4;
        private const int GWL_EXSTYLE_PROFILES = -20, WS_EX_TOOLWINDOW_PROFILES = 0x80;

        // Windows' list of running programs: names without opening any of them (Process.GetProcessById and
        // Process.ProcessName open the process to read its name, which a game has no reason to see from Whales)
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        private const uint TH32CS_SNAPPROCESS = 0x00000002;

        private WinEventProc? _foregroundProc;   // kept alive while the hook is in place
        private IntPtr _foregroundHook;
        // The game (and its run) whose profile was applied last: alt-tabbing back to it doesn't apply it again, a new run does
        private string? _activeProfileGame;
        private uint _activeProfilePid;
        private uint _lastForegroundPid;
        private string? _lastForegroundExe;
        // A profile's model that waits for another model to finish loading
        private DispatcherTimer? _profileModelRetry;
        private string? _pendingProfileModel, _pendingProfileGame, _pendingWhileLoading;
        private long _pendingSince;

        private List<GameProfile> GameProfileList => _gameProfiles ??= LoadGameProfiles();

        #region Card and list

        private FrameworkElement BuildGameProfilesCard()
        {
            _gameProfileList = new StackPanel { Margin = new Thickness(8, 2, 8, 4) };
            var card = new CardBuilder(this, "Game profiles", "Load a config and a model by themselves when you switch games")
                .AddToggle("Game Profiles", "Switch by game",
                    "When a game below starts or comes to the front, Whales loads the config and model picked for it. It only asks Windows which program is in front, and never opens the game")
                .AddElement(_gameProfileList)
                .AddAction("Add a game", "Pick a running game or its .exe, then the config and model it uses", () => OpenGameProfileEditor(null));
            UpdateGameProfileList();
            return card.Root;
        }

        private void UpdateGameProfileList()
        {
            if (_gameProfileList == null) return;
            _gameProfileList.Children.Clear();

            if (GameProfileList.Count == 0)
            {
                var empty = MakeSmall("No games yet. Add one, then switch this on.", 13);
                empty.Margin = new Thickness(6, 0, 6, 4);   // lines up with the row labels
                _gameProfileList.Children.Add(empty);
                return;
            }

            var configs = new HashSet<string>(SavedConfigFiles().Select(Path.GetFileNameWithoutExtension).OfType<string>(), StringComparer.OrdinalIgnoreCase);
            var models = new HashSet<string>(ModelNames(), StringComparer.OrdinalIgnoreCase);
            string Shown(string name, HashSet<string> existing) =>
                name.Length == 0 ? "not changed" : existing.Contains(name) ? name : $"{name} (not found)";

            foreach (var profile in GameProfileList)
            {
                var row = new Border
                {
                    Background = Res<Brush>("UI.KeyBg"),
                    BorderBrush = Res<Brush>("UI.Box"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 6, 6, 6),
                    Margin = new Thickness(0, 0, 0, 6)
                };
                bool active = IsOn("Game Profiles") && string.Equals(profile.Game, _activeProfileGame, StringComparison.OrdinalIgnoreCase);
                if (active) row.SetResourceReference(Border.BorderBrushProperty, "ThemeColor");

                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition());
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(new TextBlock
                {
                    Text = active ? $"{profile.Game}  ·  loaded last" : profile.Game,
                    FontFamily = Res<FontFamily>("UIFont"),
                    FontSize = 13.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Res<Brush>("UI.Text"),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                text.Children.Add(new TextBlock
                {
                    Text = $"Config: {Shown(profile.Config, configs)}   Model: {Shown(profile.Model, models)}",
                    FontFamily = Res<FontFamily>("UIFont"),
                    FontSize = 12,
                    Foreground = Res<Brush>("UI.TextDim"),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                grid.Children.Add(text);

                var edit = MakeButton("Edit", () => OpenGameProfileEditor(profile));
                edit.Height = 28;
                edit.Margin = new Thickness(8, 0, 6, 0);
                Grid.SetColumn(edit, 1);
                grid.Children.Add(edit);

                var remove = MakeButton("Remove", () => RemoveGameProfile(profile));
                remove.Height = 28;
                Grid.SetColumn(remove, 2);
                grid.Children.Add(remove);

                row.Child = grid;
                _gameProfileList.Children.Add(row);
            }
        }

        private void RemoveGameProfile(GameProfile profile)
        {
            GameProfileList.RemoveAll(p => string.Equals(p.Game, profile.Game, StringComparison.OrdinalIgnoreCase));
            ForgetAppliedProfile(profile.Game);
            SaveGameProfiles();
            UpdateGameProfileList();
        }

        #endregion

        #region Add or edit a game

        private void OpenGameProfileEditor(GameProfile? existing)
        {
            var ui = ProfileUi;
            ui.Show();
            ui.SetBadge("GAME", BadgeMode.Info);
            ui.Title = existing == null ? "Add a game" : $"Edit {existing.Game}";
            ui.Text = "Start the game first so it's in the list, or browse for its .exe. When the game starts, or comes to the front " +
                      "after another game in your list, Whales loads the config and the model you pick here. Alt-tabbing out and back " +
                      "keeps what you changed in between, and a model that's already loaded isn't loaded again.";
            ui.ClearRows();
            ui.SetBar(null);
            ui.Footer = "";

            var panel = new StackPanel();

            var gamePicker = new ADropdown("Game", "", "Programs with a window open right now");
            var gameBox = gamePicker.DropdownBox;
            foreach (var (exe, title) in RunningApps())
                gameBox.Items.Add(EngineItem(title.Length > 0 ? $"{title}  ({exe})" : exe, exe));
            if (existing != null) SelectOrAddGame(gameBox, existing.Game);
            panel.Children.Add(gamePicker);

            var browse = MakeButton("Browse for the game's .exe", () =>
            {
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Pick the game's .exe",
                    Filter = "Programs (*.exe)|*.exe",
                    CheckFileExists = true
                };
                if (dialog.ShowDialog(this) == true)
                    SelectOrAddGame(gameBox, Path.GetFileName(dialog.FileName));
            });
            browse.HorizontalAlignment = HorizontalAlignment.Right;
            browse.Margin = new Thickness(0, 0, 8, 10);
            panel.Children.Add(browse);

            var configPicker = new ADropdown("Config", "", "Loaded when the game comes to the front");
            var configBox = configPicker.DropdownBox;
            configBox.Items.Add(EngineItem(KeepCurrent, ""));
            foreach (string path in SavedConfigFiles())
            {
                string name = Path.GetFileNameWithoutExtension(path);
                // Default.cfg is rewritten with the current settings every time Whales closes, so it's no fixed profile
                if (string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase)) continue;
                configBox.Items.Add(EngineItem(name, name));
            }
            SelectSaved(configBox, existing?.Config ?? "");
            panel.Children.Add(configPicker);

            var modelPicker = new ADropdown("Model", "", "Loaded when the game comes to the front, unless it's already loaded");
            var modelBox = modelPicker.DropdownBox;
            modelBox.Items.Add(EngineItem(KeepCurrent, ""));
            foreach (string name in ModelNames())
                modelBox.Items.Add(EngineItem(name, name));
            SelectSaved(modelBox, existing?.Model ?? "");
            panel.Children.Add(modelPicker);

            ui.SetExtra(panel);
            ui.SetNote("Loading a config replaces settings you changed since you last saved a config. On/off switches and " +
                       "colours aren't part of configs, so they stay as they are.", null);
            ui.SetButtons(
                ("Save", true, () =>
                {
                    string? game = (gameBox.SelectedItem as ComboBoxItem)?.Tag as string;
                    string config = (configBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
                    string model = (modelBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
                    if (string.IsNullOrWhiteSpace(game))
                    {
                        ui.SetNote("Pick the game, or browse for its .exe.", StepOverlay.Red);
                        return;
                    }
                    if (config.Length == 0 && model.Length == 0)
                    {
                        ui.SetNote("Pick a config, a model or both: with neither, switching to the game changes nothing.", StepOverlay.Red);
                        return;
                    }
                    SaveGameProfileFromEditor(existing, new GameProfile(game, config, model));
                    ui.Close();
                }),
                ("Cancel", false, () => ui.Close()));
        }

        private void SaveGameProfileFromEditor(GameProfile? existing, GameProfile profile)
        {
            var list = GameProfileList;
            int index = existing == null ? -1 : list.FindIndex(p => string.Equals(p.Game, existing.Game, StringComparison.OrdinalIgnoreCase));
            // One profile per game: saving a game that's already listed replaces it
            list.RemoveAll(p => string.Equals(p.Game, profile.Game, StringComparison.OrdinalIgnoreCase)
                                || (existing != null && string.Equals(p.Game, existing.Game, StringComparison.OrdinalIgnoreCase)));
            if (index >= 0 && index <= list.Count) list.Insert(index, profile);
            else list.Add(profile);

            // The changed profile applies the next time its game comes to the front
            ForgetAppliedProfile(profile.Game);
            if (existing != null) ForgetAppliedProfile(existing.Game);

            SaveGameProfiles();
            UpdateGameProfileList();
        }

        private void SelectOrAddGame(ComboBox box, string exe)
        {
            if (!SelectTag(box, exe))
            {
                box.Items.Add(EngineItem(exe, exe));
                box.SelectedIndex = box.Items.Count - 1;
            }
        }

        /// <summary>Selects a saved config or model; one that was deleted or renamed stays visible as "(not found)" instead of
        /// quietly turning into "Don't change".</summary>
        private void SelectSaved(ComboBox box, string saved)
        {
            if (SelectTag(box, saved) || saved.Length == 0) return;
            box.Items.Add(EngineItem($"{saved} (not found)", saved));
            box.SelectedIndex = box.Items.Count - 1;
        }

        private static bool SelectTag(ComboBox box, string tag)
        {
            for (int i = 0; i < box.Items.Count; i++)
            {
                if (box.Items[i] is ComboBoxItem { Tag: string t } && string.Equals(t, tag, StringComparison.OrdinalIgnoreCase))
                {
                    box.SelectedIndex = i;
                    return true;
                }
            }
            if (box.SelectedIndex < 0 && box.Items.Count > 0) box.SelectedIndex = 0;
            return false;
        }

        private IEnumerable<string> ModelNames()
        {
            var items = _modelMenu?.ModelListBoxControl.Items.Cast<object>().Select(i => i?.ToString() ?? "");
            if (items == null)
            {
                try { items = Directory.GetFiles(Path.Combine("bin", "models"), "*.onnx").Select(Path.GetFileName).OfType<string>(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { items = Enumerable.Empty<string>(); }
            }
            return items.Where(n => n.Length > 0).Select(Path.GetFileNameWithoutExtension).OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Programs with a normal visible window (not Whales, not Explorer), with one window title each.</summary>
        private static List<(string Exe, string Title)> RunningApps()
        {
            var titles = new Dictionary<uint, string>();
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return true;
                if ((GetWindowLongForProfiles(hwnd, GWL_EXSTYLE_PROFILES) & WS_EX_TOOLWINDOW_PROFILES) != 0) return true;
                var text = new StringBuilder(256);
                if (GetWindowText(hwnd, text, text.Capacity) <= 0) return true;
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid != 0 && pid != (uint)Environment.ProcessId && !titles.ContainsKey(pid))
                    titles[pid] = text.ToString().Trim();
                return true;
            }, IntPtr.Zero);

            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "explorer.exe", "ApplicationFrameHost.exe", "TextInputHost.exe", "ShellExperienceHost.exe", "SearchHost.exe", "StartMenuExperienceHost.exe"
            };
            var names = ProcessExeNames();
            var apps = new List<(string Exe, string Title)>();
            foreach (var (pid, title) in titles)
            {
                string? exe = names.TryGetValue(pid, out var found) ? found : null;
                if (exe == null || skip.Contains(exe) || apps.Any(a => string.Equals(a.Exe, exe, StringComparison.OrdinalIgnoreCase))) continue;
                apps.Add((exe, title.Length > 60 ? title[..57] + "..." : title));
            }
            return apps.OrderBy(a => a.Title.Length > 0 ? a.Title : a.Exe, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Program file names (with their real extension) by process id, from Windows' snapshot of running programs.</summary>
        private static Dictionary<uint, string> ProcessExeNames()
        {
            var names = new Dictionary<uint, string>();
            IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return names;
            try
            {
                var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                for (bool more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                {
                    if (!string.IsNullOrEmpty(entry.szExeFile))
                        names[entry.th32ProcessID] = entry.szExeFile;
                }
            }
            finally
            {
                CloseHandle(snapshot);
            }
            return names;
        }

        private static string? ProcessExeName(uint pid) => ProcessExeNames().TryGetValue(pid, out var name) ? name : null;

        #endregion

        #region Saving

        private static List<GameProfile> LoadGameProfiles()
        {
            try
            {
                if (!File.Exists(GameProfilesPath)) return new();
                var loaded = JsonSerializer.Deserialize<List<GameProfile>>(File.ReadAllText(GameProfilesPath), ProfileJsonRead) ?? new();
                return loaded
                    .Where(p => p != null && !string.IsNullOrWhiteSpace(p.Game))
                    .Select(p => new GameProfile(Path.GetFileName(p.Game.Trim()), p.Config?.Trim() ?? "", p.Model?.Trim() ?? ""))
                    .Where(p => p.Game.Length > 0 && (p.Config.Length > 0 || p.Model.Length > 0))
                    .GroupBy(p => p.Game, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                // Keep the file before the next save replaces it with the (now empty) list
                try { File.Copy(GameProfilesPath, GameProfilesPath + ".bad", overwrite: true); }
                catch (Exception copyError) when (copyError is IOException or UnauthorizedAccessException) { }
                LogManager.Log(LogManager.LogLevel.Error,
                    $"Your game profiles couldn't be read, so the list starts empty. The old file was kept as {GameProfilesPath}.bad ({ex.Message})", true, 8000);
                return new();
            }
        }

        private void SaveGameProfiles()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(GameProfilesPath)!);
                string temp = GameProfilesPath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(GameProfileList, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temp, GameProfilesPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogManager.Log(LogManager.LogLevel.Error, $"Couldn't save the game profiles: {ex.Message}", true);
            }
        }

        #endregion

        #region Watching the window in front

        /// <summary>The "Switch by game" switch changed (also replayed at start).</summary>
        private void ApplyGameProfilesToggle()
        {
            if (IsOn("Game Profiles")) StartGameProfiles();
            else StopGameProfiles();
            UpdateGameProfileList();
        }

        private void StartGameProfiles()
        {
            if (_foregroundHook != IntPtr.Zero) return;
            _activeProfileGame = null;
            _foregroundProc = OnForegroundChanged;
            // Out of context: Windows posts the event to this (the UI) thread's message loop, nothing runs inside the game
            _foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _foregroundProc, 0, 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            if (_foregroundHook == IntPtr.Zero)
            {
                _foregroundProc = null;
                Dictionary.toggleState["Game Profiles"] = false;
                if (toggleInstances.TryGetValue("Game Profiles", out var toggle))
                    UpdateToggleUI(toggle, false);
                if (_pagesBuilt) RefreshConditionalRows();
                LogManager.Log(LogManager.LogLevel.Error, "Game profiles couldn't start: Windows didn't let Whales see which window is in front.", true);
                return;
            }
            // A listed game that is already in front (Whales itself normally is)
            CheckForegroundGame(GetForegroundWindow());
        }

        private void StopGameProfiles()
        {
            if (_foregroundHook != IntPtr.Zero)
                UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
            _foregroundProc = null;
            _activeProfileGame = null;
            _activeProfilePid = 0;
            CancelPendingProfileModel();
        }

        /// <summary>A profile was edited or removed: its game loads it again next time, and its waiting model is dropped.</summary>
        private void ForgetAppliedProfile(string game)
        {
            if (string.Equals(_activeProfileGame, game, StringComparison.OrdinalIgnoreCase))
            {
                _activeProfileGame = null;
                _activeProfilePid = 0;
            }
            if (string.Equals(_pendingProfileGame, game, StringComparison.OrdinalIgnoreCase))
                CancelPendingProfileModel();
        }

        private void CancelPendingProfileModel()
        {
            _profileModelRetry?.Stop();
            _pendingProfileModel = _pendingProfileGame = _pendingWhileLoading = null;
        }

        private void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (idObject != 0) return;   // OBJID_WINDOW: the window itself came to the front
            try
            {
                CheckForegroundGame(hwnd);
            }
            catch (Exception ex)
            {
                // Called from Windows: an exception here must never reach the message loop
                LogManager.Log(LogManager.LogLevel.Error, $"Game profiles: {ex.Message}");
            }
        }

        private void CheckForegroundGame(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || _foregroundHook == IntPtr.Zero || !IsOn("Game Profiles")) return;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId) return;

            if (pid != _lastForegroundPid)
            {
                _lastForegroundPid = pid;
                _lastForegroundExe = ProcessExeName(pid);
            }
            if (_lastForegroundExe == null) return;

            var profile = GameProfileList.FirstOrDefault(p => string.Equals(p.Game, _lastForegroundExe, StringComparison.OrdinalIgnoreCase));
            if (profile == null) return;
            // Alt-tabbing out of the game and back keeps whatever you set in between; a new run of it loads the profile again
            if (string.Equals(_activeProfileGame, profile.Game, StringComparison.OrdinalIgnoreCase) && _activeProfilePid == pid) return;

            _activeProfileGame = profile.Game;
            _activeProfilePid = pid;
            ApplyGameProfile(profile);
            UpdateGameProfileList();
        }

        private void ApplyGameProfile(GameProfile profile)
        {
            var loaded = new List<string>();
            string? problem = null;
            // A model an earlier profile was still waiting to load no longer applies
            CancelPendingProfileModel();

            // The config first: a model loaded after it uses the config's image size
            if (profile.Config.Length > 0)
            {
                var reply = RemoteLoadConfig(profile.Config);
                if (reply.Ok) loaded.Add(profile.Config);
                else problem = reply.Message;
            }

            if (profile.Model.Length > 0)
            {
                var reply = RemoteLoadModel(profile.Model);
                if (reply.Ok)
                {
                    loaded.Add(profile.Model);
                }
                else if (FileManager.CurrentlyLoadingModel)
                {
                    // Another model is still loading: load this one as soon as it's done
                    _pendingProfileModel = profile.Model;
                    _pendingProfileGame = profile.Game;
                    _pendingWhileLoading = Dictionary.lastLoadedModel;
                    _pendingSince = Stopwatch.GetTimestamp();
                    _profileModelRetry ??= CreateProfileModelRetry();
                    _profileModelRetry.Start();
                    loaded.Add(profile.Model + " (next)");
                }
                else
                {
                    problem ??= reply.Message;
                }
            }

            string game = Path.GetFileNameWithoutExtension(profile.Game);
            LogManager.Log(LogManager.LogLevel.Info, problem == null
                ? $"Game profile for {profile.Game}: loaded {string.Join(" and ", loaded)}"
                : $"Game profile for {profile.Game}: {problem}");
            if (problem == null)
                AnnounceHotkey(game, loaded.Count > 0 ? string.Join(" · ", loaded) : "no change", ThemeManager.ThemeColor, HotkeyTone.Neutral);
            else
                AnnounceHotkey(game, problem, HotkeyIndicator.OffColor, HotkeyTone.Off);
        }

        /// <summary>Says so, and lets the game load its profile again the next time it comes to the front.</summary>
        private void ProfileModelFailed(string game, string model, string reason)
        {
            LogManager.Log(LogManager.LogLevel.Warning, $"Game profile for {game} couldn't load {model}: {reason}");
            AnnounceHotkey(Path.GetFileNameWithoutExtension(game), $"{model} didn't load", HotkeyIndicator.OffColor, HotkeyTone.Off);
            if (string.Equals(_activeProfileGame, game, StringComparison.OrdinalIgnoreCase))
            {
                _activeProfileGame = null;
                _activeProfilePid = 0;
                UpdateGameProfileList();
            }
        }

        private DispatcherTimer CreateProfileModelRetry()
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) =>
            {
                string? model = _pendingProfileModel, game = _pendingProfileGame;
                if (model == null || game == null || !IsOn("Game Profiles"))
                {
                    CancelPendingProfileModel();
                    return;
                }
                // Another game's profile took over, or a model was picked by hand meanwhile: that choice wins
                if (!string.Equals(_activeProfileGame, game, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Dictionary.lastLoadedModel, _pendingWhileLoading, StringComparison.OrdinalIgnoreCase))
                {
                    CancelPendingProfileModel();
                    return;
                }
                if (FileManager.CurrentlyLoadingModel)
                {
                    if (Stopwatch.GetElapsedTime(_pendingSince).TotalSeconds < MaxModelWaitSeconds) return;
                    CancelPendingProfileModel();
                    ProfileModelFailed(game, model, "the model before it was still loading after 10 minutes");
                    return;
                }
                CancelPendingProfileModel();
                var reply = RemoteLoadModel(model);
                if (!reply.Ok) ProfileModelFailed(game, model, reply.Message);
            };
            return timer;
        }

        #endregion
    }
}
