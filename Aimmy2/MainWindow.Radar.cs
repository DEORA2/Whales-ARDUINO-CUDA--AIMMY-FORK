using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using UILibrary;
using Visuality;
using Whales2.Class;
using Whales2.Radar;
using Whales2.Theme;
using Whales2.UILibrary;

namespace Whales2
{
    /// <summary>
    /// Radar: sudden sounds in the game's audio (steps, shots) placed around you, on the page, in a pop-out window and over
    /// the game. The audio is read through Windows' own audio interface on a background thread; nothing is recorded or saved.
    /// </summary>
    public partial class MainWindow
    {
        private const string RadarPage = "Radar";
        private const int RadarRecentCount = 6;
        private const string RadarListenGame = "Game sound", RadarListenInput = "Input device", RadarDefaultOutput = "Windows default";
        private static readonly string[] RadarTabNames = { "Audio", "Style", "Overlay" };
        private static readonly (string Label, ChannelMode Mode)[] RadarChannelChoices =
            { ("Auto detect", ChannelMode.Auto), ("Stereo", ChannelMode.Stereo), ("5.1 surround", ChannelMode.Surround51), ("7.1 surround", ChannelMode.Surround71) };
        private static readonly Color RadarGreen = Color.FromRgb(0x3D, 0xDC, 0x84), RadarAmber = Color.FromRgb(0xFF, 0xB0, 0x3B),
            RadarRed = Color.FromRgb(0xFF, 0x4D, 0x5E), RadarDim = Color.FromRgb(0x8D, 0x99, 0xA3);

        private readonly RadarAudio _radarAudio = new();
        private readonly RadarBlips _radarBlips = new();
        private readonly List<(Button Button, string Tab)> _radarTabButtons = new();
        private readonly List<(Button Button, RadarPresets.Preset Preset)> _radarPresetButtons = new();
        private readonly List<SoundEvent> _radarRecent = new();
        private readonly List<(Ellipse Dot, SoundKind Kind)> _radarLegendDots = new();
        private string _radarTab = "Audio";
        private List<AudioSource> _radarSources = new();
        private bool _radarSourcesListed, _radarSourcesUpdating, _radarRetryPending, _radarDefaultCheckPending;
        private string? _radarDevicesShown;
        private int _radarListing;                  // bumped per device listing; only the newest one is used         // the list the Device box was filled from (refilled only when it changes)
        private RadarSettings _radarSettings = new();
        private RadarStyle? _radarStyle;
        private RadarView? _radarView;
        private RadarLevelBar? _radarLevel;
        private RadarPopoutWindow? _radarPopout;
        private RadarOverlayWindow? _radarOverlay;
        private DispatcherTimer? _radarTimer;
        private ADropdown? _radarListenDropdown, _radarDeviceDropdown, _radarChannelDropdown;
        private TextBlock? _radarPillText, _radarStatusText, _radarLevelText, _radarCounts, _radarRecentEmpty;
        private Border? _radarPill;
        private StackPanel? _radarRecentList;
        private Button? _radarListenButton, _radarPopoutButton, _radarOverlayButton;
        private bool _radarPageVisible;
        private string? _radarStartedKey;           // the device and channel layout the capture runs with
        private long _radarStartedAt, _radarLastLoud, _radarRecentDrawn, _radarLastRetry, _radarStatusDrawn, _radarLastDefaultCheck, _radarCloseSaved;
        private double _radarRmsShown = -120, _radarPeakShown = -120;
        private int _radarShots, _radarSteps, _radarOther;

        #region Page

        private FrameworkElement BuildRadarPage()
        {
            UpdateRadarSettings();
            _radarStyle = BuildRadarStyle();

            var columns = MakeColumns(out var wide, out _, out var side, firstSpansTwo: true);
            wide.Children.Add(BuildRadarDisplayCard());
            side.Children.Add(BuildRadarSettingsCard());
            columns.Margin = PageMargin;

            _radarTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher) { Interval = TimeSpan.FromMilliseconds(33) };
            _radarTimer.Tick += (_, _) => RadarTick();
            ThemeManager.ThemeChanged += OnRadarThemeChanged;
            StateChanged += (_, _) => EnsureRadarTimer();
            IsVisibleChanged += (_, _) => EnsureRadarTimer();

            SetRadarTab(_radarTab);
            ApplyRadarStyle();
            UpdateRadarPresetButtons();
            UpdateRadarButtons();
            _ = RefreshRadarSourcesAsync();
            return MakeScrollPage(columns);
        }

        private FrameworkElement BuildRadarDisplayCard()
        {
            var card = new CardBuilder(this, "Radar",
                "Sounds around you from the game's audio. You're in the middle facing up; the closer to the middle, the louder it was");

            // Status pill and text, then Start, Pop-out and In-game
            var bar = new Grid { Margin = new Thickness(14, 2, 14, 10) };
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.ColumnDefinitions.Add(new ColumnDefinition());
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _radarPillText = new TextBlock { FontSize = 11, FontWeight = FontWeights.Bold, Text = "OFF" };
            _radarPill = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 3, 10, 3),
                VerticalAlignment = VerticalAlignment.Center,
                Child = _radarPillText
            };
            bar.Children.Add(_radarPill);
            _radarStatusText = MakeSmall("", 12);
            _radarStatusText.Margin = new Thickness(10, 0, 10, 0);
            _radarStatusText.VerticalAlignment = VerticalAlignment.Center;
            _radarStatusText.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(_radarStatusText, 1);
            bar.Children.Add(_radarStatusText);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            _radarListenButton = RadarBarButton("Start", () => ClickRadarToggle("Audio Radar"), "Start or stop listening");
            _radarPopoutButton = RadarBarButton("Pop-out", ToggleRadarPopout, "The radar in its own window you can move and resize");
            _radarOverlayButton = RadarBarButton("In-game", () => ClickRadarToggle("Radar Overlay"), "The radar drawn over the game");
            buttons.Children.Add(_radarListenButton);
            buttons.Children.Add(_radarPopoutButton);
            buttons.Children.Add(_radarOverlayButton);
            Grid.SetColumn(buttons, 2);
            bar.Children.Add(buttons);
            card.AddElement(bar);

            // The radar stays square: as tall as the card is wide, within limits
            _radarView = new RadarView { Height = 460 };
            var host = new Grid { Margin = new Thickness(14, 0, 14, 4) };
            host.Children.Add(_radarView);
            host.SizeChanged += (_, e) =>
            {
                // More than the scrollbar's width: the scrollbar coming and going (which changes the width) can't
                // resize the radar back and forth
                double h = Math.Clamp(e.NewSize.Width, 260, 560);
                if (Math.Abs(_radarView.Height - h) > 8) _radarView.Height = h;
            };
            card.AddElement(host);

            var legend = new WrapPanel { Margin = new Thickness(16, 4, 16, 2), HorizontalAlignment = HorizontalAlignment.Center };
            foreach (var (kind, label) in new[] { (SoundKind.Shot, "Gunfire"), (SoundKind.Step, "Footsteps"), (SoundKind.Sound, "Other sounds") })
            {
                var dot = new Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
                _radarLegendDots.Add((dot, kind));
                var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 10, 0) };
                item.Children.Add(dot);
                item.Children.Add(MakeSmall(label, 12));
                legend.Children.Add(item);
            }
            card.AddElement(legend);

            var recentHead = new Grid { Margin = new Thickness(16, 12, 16, 4) };
            recentHead.Children.Add(new TextBlock { Text = "Recent sounds", Style = Res<Style>("UI.CardTitle"), FontSize = 13 });
            _radarCounts = MakeSmall("", 11.5);
            _radarCounts.HorizontalAlignment = HorizontalAlignment.Right;
            _radarCounts.VerticalAlignment = VerticalAlignment.Center;
            recentHead.Children.Add(_radarCounts);
            card.AddElement(recentHead);
            _radarRecentEmpty = MakeSmall("Nothing heard yet", 12);
            _radarRecentEmpty.Margin = new Thickness(16, 2, 16, 8);
            card.AddElement(_radarRecentEmpty);
            _radarRecentList = new StackPanel { Margin = new Thickness(16, 0, 16, 8) };
            card.AddElement(_radarRecentList);
            return card.Root;
        }

        private Button RadarBarButton(string text, Action onClick, string toolTip)
        {
            var button = MakeButton(text, onClick);
            button.Height = 30;
            button.MinWidth = 76;
            button.Margin = new Thickness(8, 0, 0, 0);
            button.ToolTip = toolTip;
            return button;
        }

        private FrameworkElement BuildRadarSettingsCard()
        {
            Func<bool> audio = () => _radarTab == "Audio", style = () => _radarTab == "Style", overlay = () => _radarTab == "Overlay";
            Func<bool> audioAdvanced = () => audio() && ShowAdvanced;
            Action<ASlider> detection = s => s.Slider.ValueChanged += (_, _) => RadarDetectionChanged();
            Action<ASlider> look = s => s.Slider.ValueChanged += (_, _) => RadarStyleSettingChanged();
            Action<ASlider> placement = s => s.Slider.ValueChanged += (_, _) => RadarOverlaySettingChanged();

            var card = new CardBuilder(this, "Radar settings", "Where the sound comes from, what counts, and how it looks");

            var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 2, 14, 8) };
            foreach (var tab in RadarTabNames)
            {
                var button = MakeButton(tab, () => SetRadarTab(tab));
                button.Height = 30;
                button.MinWidth = 76;
                button.Margin = new Thickness(0, 0, 8, 0);
                _radarTabButtons.Add((button, tab));
                tabs.Children.Add(button);
            }
            card.AddElement(tabs);

            // Audio: the device, its channels, the level and what counts as a sound
            _radarListenDropdown = new ADropdown("Listen to", "",
                "Game sound is what you hear, from an output device. Input device is a capture card's audio, line-in or a virtual cable");
            _radarListenDropdown.DropdownBox.Items.Add(RadarItem(RadarListenGame, true));
            _radarListenDropdown.DropdownBox.Items.Add(RadarItem(RadarListenInput, false));
            _radarListenDropdown.DropdownBox.SelectedIndex = RadarDeviceSettings.Loopback ? 0 : 1;
            _radarListenDropdown.DropdownBox.SelectionChanged += (_, _) => RadarListenChanged();

            _radarDeviceDropdown = new ADropdown("Device", "", "Where that sound plays or comes in. Use the output your game plays to");
            _radarDeviceDropdown.DropdownBox.Items.Add(RadarItem("Looking for devices…", null));
            _radarDeviceDropdown.DropdownBox.SelectedIndex = 0;
            _radarDeviceDropdown.DropdownBox.SelectionChanged += (_, _) => RadarDeviceChanged();

            _radarChannelDropdown = new ADropdown("Channels", "",
                "Stereo gives left or right only: front and back can't be told apart. 5.1 and 7.1 (Windows' speaker setup, or " +
                "a virtual surround output like Sonar's) place sounds all around you. Auto uses the device's own layout");
            foreach (var (label, mode) in RadarChannelChoices) _radarChannelDropdown.DropdownBox.Items.Add(RadarItem(label, mode));
            _radarChannelDropdown.DropdownBox.SelectedIndex = Math.Max(0, Array.FindIndex(RadarChannelChoices, c => c.Mode == RadarDeviceSettings.Channels));
            _radarChannelDropdown.DropdownBox.SelectionChanged += (_, _) => RadarChannelsChanged();

            card.AddToggle("Audio Radar", "Listen",
                    "Turns the radar on. Only sudden sounds (steps, shots, reloads) are placed; steady sound and music are ignored. Nothing is recorded or saved",
                    when: audio)
                .AddElement(_radarListenDropdown, when: audio)
                .AddElement(_radarDeviceDropdown, when: audio)
                .AddElement(_radarChannelDropdown, when: audio)
                .AddAction("Refresh devices", "Look for audio devices again, after plugging one in or changing Windows' sound settings",
                    () => _ = RefreshRadarSourcesAsync(), when: audio)
                .AddElement(BuildRadarLevelRow(), when: audio)
                .AddElement(BuildRadarPresetRow(), when: audio)
                .AddSlider("Radar Noise Floor", "Noise floor", "dB", 1, 1, -90, -20,
                    "Sounds whose peak stays below this are ignored: the amber mark on the meter, on the same scale. Put it just above the " +
                    "level while the game is quiet. Games mix quietly: Apex's own gunfire measures about -50 here",
                    detection, when: audio)
                .AddSlider("Radar Distance Range", "Distance range", "dB", 1, 1, 10, 50,
                    "How much quieter than the loudest recent sounds (your own gunfire, a fight next to you) a sound is when it shows " +
                    "as far. The loudest level (green mark) follows the game's volume by itself. Raise this if too much shows as far",
                    detection, when: audio)
                .AddSlider("Radar Shot Threshold", "Gunfire threshold", "", 0.05, 0.05, 0.3, 1,
                    "How sure it must be that a sound is a shot (loud, bright, ringing) to show it as one. Lower marks more sounds as gunfire",
                    detection, when: audio)
                .AddSlider("Radar Suppression", "Repeat suppression", "ms", 10, 10, 0, 1000,
                    "After a sound, others from the same direction are skipped this long: echoes, and one blip per burst of fire",
                    detection, when: audio)
                .AddSlider("Radar Onset", "Sensitivity", "dB", 0.5, 0.5, 3, 15,
                    "How much louder than the moment before a sound must be. Lower finds quieter steps, and more noise", detection, when: audioAdvanced)
                .AddSlider("Radar Low Cut", "Low cut", "Hz", 10, 10, 20, 1000,
                    "Ignores everything below this: rumble, explosions' boom and music bass", detection, when: audioAdvanced)
                .AddSlider("Radar High Cut", "High cut", "Hz", 100, 100, 2000, 16000,
                    "Ignores everything above this: hiss and very bright effects", detection, when: audioAdvanced)
                .AddToggle("Radar Ignore Centered", "Ignore centred sounds",
                    "Stereo only: sounds equally loud on both sides (your own steps and shots, voice chat) aren't placed", when: audio)
                .AddToggle("Radar Show Shots", "Show gunfire", null, when: audio)
                .AddToggle("Radar Show Steps", "Show footsteps", null, when: audio)
                .AddToggle("Radar Show Sounds", "Show other sounds", "Sudden sounds that are neither: doors, reloads, impacts", when: audio);

            // Style: colours and what's drawn
            card.AddDropdown("Radar Theme", "Theme", "Whales follows your theme colour", RadarPalette.Names, d =>
                    d.DropdownBox.SelectionChanged += (_, _) => RadarStyleSettingChanged(), when: style)
                .AddToggle("Radar Sweep", "Sweep", "A turning scan line", when: style)
                .AddToggle("Radar Labels", "Labels", "SHOT or STEP over each blip, with ×N for repeats from the same place", when: style)
                .AddToggle("Radar Trails", "Trails", "Where a moving sound was a moment ago", when: style)
                .AddSlider("Radar Rings", "Rings", "", 1, 1, 2, 6, null, look, when: style)
                .AddSlider("Radar Blip Size", "Blip size", "%", 5, 5, 50, 200, null, look, when: style)
                .AddSlider("Radar Fade", "Fade time", "s", 0.1, 0.1, 0.5, 8, "How long a sound stays on the radar", look, when: style)
                .AddSlider("Radar Background", "Background", "%", 5, 5, 0, 100,
                    "How solid the radar's disc is. Lower lets the game show through the in-game radar", look, when: style);

            // Overlay: the in-game radar and the pop-out
            card.AddToggle("Radar Overlay", "In-game radar",
                    "Drawn over the game (borderless or windowed, not exclusive fullscreen). Clicks go through it, and the model, " +
                    "recordings and streams never see it", when: overlay)
                .AddDropdown("Radar Overlay Position", "Position", "On the display the model watches", RadarPlacement.Anchors, d =>
                    d.DropdownBox.SelectionChanged += (_, _) => RadarOverlaySettingChanged(), when: overlay)
                .AddSlider("Radar Overlay Size", "Size", "px", 10, 10, 120, 700, null, placement, when: overlay)
                .AddSlider("Radar Overlay X", "Distance from the side", "px", 1, 1, 0, 800, null, placement, when: overlay)
                .AddSlider("Radar Overlay Y", "Distance from the top or bottom", "px", 1, 1, 0, 800, null, placement, when: overlay)
                .AddSlider("Radar Overlay Opacity", "Opacity", "%", 5, 5, 10, 100, null, placement, when: overlay)
                .AddAction("Pop-out window", "Open or close the radar in its own window, for a second monitor", ToggleRadarPopout, when: overlay)
                .AddToggle("Radar Popout On Top", "Pop-out stays on top", "Keeps the pop-out window above other windows", when: overlay);
            return card.Root;
        }

        private FrameworkElement BuildRadarLevelRow()
        {
            var stack = new StackPanel { Margin = new Thickness(14, 6, 14, 10) };
            var head = new Grid();
            head.Children.Add(MakeSmall("Input level", 12));
            _radarLevelText = MakeSmall("", 11.5);
            _radarLevelText.HorizontalAlignment = HorizontalAlignment.Right;
            head.Children.Add(_radarLevelText);
            stack.Children.Add(head);
            _radarLevel = new RadarLevelBar { Height = 10, Margin = new Thickness(0, 6, 0, 0) };
            stack.Children.Add(_radarLevel);
            return stack;
        }

        private FrameworkElement BuildRadarPresetRow()
        {
            var stack = new StackPanel { Margin = new Thickness(14, 4, 14, 8) };
            stack.Children.Add(MakeSmall("Presets", 12));
            var wrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            foreach (var preset in RadarPresets.All)
            {
                var button = MakeButton(preset.Name, () => ApplyRadarPreset(preset));
                button.Height = 28;
                button.Margin = new Thickness(0, 0, 6, 6);
                button.ToolTip = preset.Description;
                _radarPresetButtons.Add((button, preset));
                wrap.Children.Add(button);
            }
            stack.Children.Add(wrap);
            return stack;
        }

        private ComboBoxItem RadarItem(string label, object? tag) => new()
        {
            Content = label,
            Tag = tag,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0, 0, 0)),
            FontFamily = TryFindResource("UIFont") as FontFamily
        };

        private void SetRadarTab(string tab)
        {
            _radarTab = tab;
            foreach (var (button, t) in _radarTabButtons)
                button.Style = Res<Style>(t == tab ? "UI.PrimaryButton" : "UI.GhostButton");
            if (_pagesBuilt) RefreshConditionalRows();
        }

        /// <summary>Flips a radar switch as if its row was clicked (saves it, runs its action and redraws the row).</summary>
        private void ClickRadarToggle(string key)
        {
            if (toggleInstances.TryGetValue(key, out var toggle))
                toggle.Reader.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }

        /// <summary>Starts or stops the page's refresh as it's shown or left (from ShowPage).</summary>
        private void SetRadarVisible(bool visible)
        {
            _radarPageVisible = visible;
            if (visible)
            {
                UpdateRadarStatus(force: true);
                UpdateRadarRecent(force: true);
                RenderRadarViews();
            }
            EnsureRadarTimer();
        }

        #endregion

        #region Devices

        private async Task RefreshRadarSourcesAsync()
        {
            int listing = ++_radarListing;
            List<AudioSource> sources;
            try
            {
                // COM on a pool thread (MTA); listing activates each device, which can take a moment
                sources = await Task.Run(RadarAudio.ListSources);
            }
            catch (Exception ex)
            {
                global::Other.LogManager.Log(global::Other.LogManager.LogLevel.Warning, $"Couldn't list the audio devices: {ex.Message}");
                sources = new();
            }
            // A newer listing started meanwhile (Refresh clicked during a retry): it has the fresher list and applies it
            if (listing != _radarListing) return;
            _radarSources = sources;
            _radarSourcesListed = true;
            FillRadarDevices();
            // Restart on the device as listed now (a device that came back, or one that changed format)
            _radarStartedKey = null;
            if (IsOn("Audio Radar")) ApplyRadarListening();
            else UpdateRadarStatus(force: true);
        }

        /// <summary>The devices of the chosen kind, the saved one selected. A saved device that's missing stays listed as "(not found)".</summary>
        private void FillRadarDevices()
        {
            if (_radarDeviceDropdown == null) return;
            bool loopback = RadarDeviceSettings.Loopback;
            string? savedId = RadarDeviceSettings.SourceId, savedName = RadarDeviceSettings.SourceName;
            var devices = _radarSources.Where(s => s.Loopback == loopback).ToList();
            string shown = string.Join("\n", devices.Select(s => $"{s.Id}|{s.Name}|{s.ShortName}|{s.Channels}|{s.SampleRate}|{s.IsDefault}")) + $"\n{loopback}|{savedId}|{savedName}";
            if (shown == _radarDevicesShown) return;
            _radarDevicesShown = shown;

            _radarSourcesUpdating = true;
            try
            {
                var box = _radarDeviceDropdown.DropdownBox;
                box.Items.Clear();
                int select = -1;
                if (loopback)
                {
                    var current = devices.FirstOrDefault(s => s.IsDefault);
                    box.Items.Add(RadarItem(current != null ? $"{RadarDefaultOutput} ({RadarDeviceName(current, devices)})" : RadarDefaultOutput, null));
                    if (savedId == null) select = 0;
                }
                foreach (var source in devices)
                {
                    var item = RadarItem(RadarDeviceName(source, devices), source);
                    item.ToolTip = source.Name + (source.LayoutText.Length > 0 ? $" · {source.LayoutText}" : "");
                    box.Items.Add(item);
                    if (select < 0 && savedId != null && (source.Id == savedId || source.Name == savedName)) select = box.Items.Count - 1;
                }
                if (select < 0 && savedId != null)
                {
                    // Unplugged (or turned off): keep showing it as chosen, so it's used again once it's back
                    box.Items.Add(RadarItem($"{savedName ?? "Chosen device"} (not found)", "missing"));
                    select = box.Items.Count - 1;
                }
                if (select < 0 && box.Items.Count > 0) select = 0;
                box.SelectedIndex = select;
            }
            finally
            {
                _radarSourcesUpdating = false;
            }
        }

        /// <summary>The device's own short name ("Speakers"), or its full name when two of the list share the short one.</summary>
        private static string RadarDeviceName(AudioSource source, List<AudioSource> list) =>
            list.Count(s => s.ShortName == source.ShortName) > 1 ? source.Name : source.ShortName;

        private void RadarListenChanged()
        {
            if (_radarSourcesUpdating || _radarListenDropdown?.DropdownBox.SelectedItem is not ComboBoxItem { Tag: bool loopback }) return;
            if (loopback == RadarDeviceSettings.Loopback) return;
            // Another kind of device: its default (game sound) or its first one (inputs) until one is picked
            RadarDeviceSettings.SetSource(null, loopback);
            FillRadarDevices();
            RadarDeviceChanged();
        }

        private void RadarDeviceChanged()
        {
            if (_radarSourcesUpdating || _radarDeviceDropdown == null) return;
            // No selection: no device of this kind at all. Applying stops the old capture and says so
            var item = _radarDeviceDropdown.DropdownBox.SelectedItem as ComboBoxItem;
            if (item?.Tag is "missing") return;
            var source = item?.Tag as AudioSource;
            if (source?.Id != RadarDeviceSettings.SourceId)
            {
                RadarDeviceSettings.SetSource(source, RadarDeviceSettings.Loopback);
                // A missing device listed as "(not found)" isn't the choice any more: drop it from the list
                FillRadarDevices();
            }
            _radarStartedKey = null;
            if (IsOn("Audio Radar")) ApplyRadarListening();
            else UpdateRadarStatus(force: true);
        }

        private void RadarChannelsChanged()
        {
            if (_radarChannelDropdown?.DropdownBox.SelectedItem is not ComboBoxItem { Tag: ChannelMode mode }) return;
            if (mode == RadarDeviceSettings.Channels) return;
            RadarDeviceSettings.SetChannels(mode);
            if (IsOn("Audio Radar")) ApplyRadarListening();
        }

        /// <summary>The device to listen to: the saved one, Windows' default output, or the first input. Null when it's missing.</summary>
        private AudioSource? ResolveRadarSource()
        {
            bool loopback = RadarDeviceSettings.Loopback;
            string? id = RadarDeviceSettings.SourceId, name = RadarDeviceSettings.SourceName;
            var devices = _radarSources.Where(s => s.Loopback == loopback).ToList();
            if (id == null) return loopback ? devices.FirstOrDefault(s => s.IsDefault) ?? devices.FirstOrDefault() : devices.FirstOrDefault();
            return devices.FirstOrDefault(s => s.Id == id) ?? devices.FirstOrDefault(s => s.Name == name);
        }

        #endregion

        #region Listening

        /// <summary>The Listen switch changed, or the device did: start, restart or stop the capture.</summary>
        private void ApplyRadarListening()
        {
            long now = Stopwatch.GetTimestamp();
            SaveRadarCloseLevel();
            if (!IsOn("Audio Radar"))
            {
                _radarAudio.Stop();
                _radarStartedKey = null;
                _radarBlips.Clear();
                _radarRmsShown = _radarPeakShown = -120;
            }
            else if (_radarSourcesListed && ResolveRadarSource() is { } source)
            {
                string key = source.Id + "|" + RadarDeviceSettings.Channels;
                if (key != _radarStartedKey || _radarAudio.Problem != null)
                {
                    UpdateRadarSettings();
                    _radarAudio.Start(source, RadarDeviceSettings.Channels, () => Volatile.Read(ref _radarSettings),
                        RadarDeviceSettings.CloseLevelFor(source.Id));
                    _radarStartedKey = key;
                    _radarStartedAt = _radarLastLoud = now;
                    _radarBlips.Clear();
                }
            }
            else
            {
                // Still listing, or the chosen device is missing: the status says which (and the tick looks for it again)
                _radarAudio.Stop();
                _radarStartedKey = null;
                _radarRmsShown = _radarPeakShown = -120;
            }
            UpdateRadarMeter();
            UpdateRadarButtons();
            UpdateRadarStatus(force: true);
            EnsureRadarTimer();
            RenderRadarViews();
        }

        /// <summary>The settings the audio thread reads (swapped whole, never changed in place).</summary>
        private void UpdateRadarSettings()
        {
            double low = Setting("Radar Low Cut", 150), high = Setting("Radar High Cut", 6000);
            Volatile.Write(ref _radarSettings, new RadarSettings
            {
                NoiseFloorDb = Setting("Radar Noise Floor", -75),
                DistanceRangeDb = Setting("Radar Distance Range", 28),
                OnsetDb = Setting("Radar Onset", 6),
                ShotThreshold = Setting("Radar Shot Threshold", 0.5),
                SuppressionMs = Setting("Radar Suppression", 300),
                LowCutHz = low,
                HighCutHz = Math.Max(high, low + 500),
                IgnoreCentered = IsOn("Radar Ignore Centered")
            });
        }

        /// <summary>A slider's value from the settings (so it works before the page exists and right after a config load).</summary>
        private static double Setting(string key, double fallback)
        {
            if (!Dictionary.sliderSettings.TryGetValue(key, out var value)) return fallback;
            try
            {
                double d = Convert.ToDouble(value);
                return double.IsFinite(d) ? d : fallback;
            }
            catch
            {
                return fallback;
            }
        }

        private static string RadarChoice(string key, string fallback) =>
            Dictionary.dropdownState.TryGetValue(key, out var value) && Convert.ToString((object?)value) is { Length: > 0 } s ? s : fallback;

        private void RadarDetectionChanged()
        {
            UpdateRadarSettings();
            UpdateRadarPresetButtons();
            UpdateRadarMeter();
        }

        private void ApplyRadarPreset(RadarPresets.Preset preset)
        {
            foreach (var (key, value) in RadarPresetValues(preset))
            {
                if (_sliders.TryGetValue(key, out var slider)) slider.Slider.Value = Math.Clamp(value, slider.Slider.Minimum, slider.Slider.Maximum);
                else Dictionary.sliderSettings[key] = value;
            }
            RadarDetectionChanged();
        }

        private static (string Key, double Value)[] RadarPresetValues(RadarPresets.Preset p) => new[]
        {
            ("Radar Noise Floor", p.NoiseFloorDb), ("Radar Onset", p.OnsetDb), ("Radar Shot Threshold", p.ShotThreshold),
            ("Radar Suppression", p.SuppressionMs), ("Radar Low Cut", p.LowCutHz), ("Radar High Cut", p.HighCutHz)
        };

        /// <summary>The preset the sliders match is highlighted (none once a slider is moved off it).</summary>
        private void UpdateRadarPresetButtons()
        {
            foreach (var (button, preset) in _radarPresetButtons)
            {
                bool match = RadarPresetValues(preset).All(v => Math.Abs(Setting(v.Key, double.NaN) - v.Value) < 1e-6);
                button.Style = Res<Style>(match ? "UI.PrimaryButton" : "UI.GhostButton");
            }
        }

        #endregion

        #region Drawing

        private RadarStyle BuildRadarStyle() => new(
            RadarPalette.For(RadarChoice("Radar Theme", "Whales"), ThemeManager.ThemeColor),
            IsOn("Radar Sweep"), IsOn("Radar Labels"), IsOn("Radar Trails"),
            Setting("Radar Blip Size", 100) / 100, Setting("Radar Fade", 2.5), (int)Setting("Radar Rings", 4),
            Setting("Radar Background", 85) / 100);

        private void RadarStyleSettingChanged()
        {
            if (_suppressDropdownSideEffects) return;
            ApplyRadarStyle();
        }

        private void OnRadarThemeChanged(object? sender, Color color) => Dispatcher.BeginInvoke(ApplyRadarStyle);

        /// <summary>Redraws every radar with the Style settings (and the theme colour).</summary>
        private void ApplyRadarStyle()
        {
            _radarStyle = BuildRadarStyle();
            bool frontBack = RadarFrontBackKnown;
            _radarView?.SetStyle(_radarStyle, frontBack);
            _radarPopout?.View.SetStyle(_radarStyle, frontBack);
            _radarOverlay?.View.SetStyle(_radarStyle, frontBack);
            foreach (var (dot, kind) in _radarLegendDots)
            {
                var brush = new SolidColorBrush(_radarStyle.Palette.ColorOf(kind));
                brush.Freeze();
                dot.Fill = brush;
            }
            UpdateRadarRecent(force: true);
            RenderRadarViews();
        }

        /// <summary>False only while a stereo source runs: then only left and right are known.</summary>
        private bool RadarFrontBackKnown => !_radarAudio.Running || _radarAudio.FrontBackKnown;

        /// <summary>Runs the 30 fps refresh while the radar listens and is shown somewhere.</summary>
        private void EnsureRadarTimer()
        {
            if (_radarTimer == null) return;
            bool run = IsOn("Audio Radar") && (RadarPageShown || _radarPopout?.IsVisible == true || _radarOverlay?.IsVisible == true);
            if (run && !_radarTimer.IsEnabled) _radarTimer.Start();
            else if (!run && _radarTimer.IsEnabled) _radarTimer.Stop();
        }

        private bool RadarPageShown => _radarPageVisible && IsVisible && WindowState != WindowState.Minimized;

        private void RadarTick()
        {
            long now = Stopwatch.GetTimestamp();
            var style = _radarStyle ??= BuildRadarStyle();

            var events = _radarAudio.TakeEvents();
            if (events.Count > 0) AddRadarEvents(events);
            _radarBlips.Expire(now, style.FadeSeconds);

            var (rms, peak) = _radarAudio.TakeLevel();
            if (!double.IsFinite(rms)) rms = -120;
            if (!double.IsFinite(peak)) peak = -120;
            if (peak > _radarSettings.NoiseFloorDb) _radarLastLoud = now;
            // The meter: RMS eased, the peak held and falling back
            _radarRmsShown = rms > _radarRmsShown ? rms : _radarRmsShown * 0.75 + rms * 0.25;
            _radarPeakShown = Math.Max(peak, _radarPeakShown - 1.2);

            // A source that stopped on its own (unplugged, format changed), or the chosen one that isn't there (never started):
            // look for it again every few seconds
            bool stalled = IsOn("Audio Radar") && _radarSourcesListed && !_radarAudio.Running &&
                           (_radarAudio.Problem != null || _radarStartedKey == null);
            if (stalled && !_radarRetryPending && !_radarDefaultCheckPending && _radarDeviceDropdown?.DropdownBox.IsDropDownOpen != true &&
                Seconds(now - _radarLastRetry) > 5)
            {
                _radarLastRetry = now;
                _ = RetryRadarSourcesAsync();
            }

            // Following Windows' default output: switch when the default changes (a headset plugged in, a new default picked)
            if (IsOn("Audio Radar") && RadarDeviceSettings.Loopback && RadarDeviceSettings.SourceId == null && _radarAudio.Running &&
                !_radarDefaultCheckPending && !_radarRetryPending && _radarDeviceDropdown?.DropdownBox.IsDropDownOpen != true &&
                Seconds(now - _radarLastDefaultCheck) > 3)
            {
                _radarLastDefaultCheck = now;
                _ = CheckRadarDefaultDeviceAsync();
            }

            if (_radarAudio.Running && Seconds(now - _radarCloseSaved) > 30) SaveRadarCloseLevel();

            UpdateRadarStatus();
            if (RadarPageShown)
            {
                UpdateRadarMeter();
                UpdateRadarRecent(force: events.Count > 0);
            }
            RenderRadarViews(now);
        }

        private void UpdateRadarMeter()
        {
            var settings = _radarSettings;
            double close = _radarAudio.Running ? _radarAudio.LoudReferenceDb : double.NaN;
            _radarLevel?.Set(_radarRmsShown, _radarPeakShown, settings.NoiseFloorDb, ThemeManager.ThemeColor, close, settings.DistanceRangeDb);
            if (_radarLevelText != null)
                _radarLevelText.Text = _radarAudio.Running
                    ? $"Level {Db(_radarRmsShown)} · Peak {Db(_radarPeakShown)} · Close {(double.IsFinite(close) ? close.ToString("0") : "—")} · Floor {settings.NoiseFloorDb:0} dB"
                    : $"Floor {settings.NoiseFloorDb:0} dB";
        }

        /// <summary>Remembers the close level learnt on the running device, so the next start places sounds right away.</summary>
        private void SaveRadarCloseLevel()
        {
            if (_radarAudio.Running && _radarAudio.Source is { } source)
                RadarDeviceSettings.SetCloseLevel(source.Id, _radarAudio.LoudReferenceDb);
            _radarCloseSaved = Stopwatch.GetTimestamp();
        }

        private async Task CheckRadarDefaultDeviceAsync()
        {
            _radarDefaultCheckPending = true;
            try
            {
                string? id = await Task.Run(Wasapi.DefaultRenderId);
                if (id == null || id == _radarAudio.Source?.Id || !IsOn("Audio Radar") || RadarDeviceSettings.SourceId != null) return;
                _radarRetryPending = true;
                try { await RefreshRadarSourcesAsync(); }
                finally { _radarRetryPending = false; }
            }
            catch (Exception ex)
            {
                global::Other.LogManager.Log(global::Other.LogManager.LogLevel.Warning, $"Couldn't read Windows' default output device: {ex.Message}");
            }
            finally
            {
                _radarDefaultCheckPending = false;
            }
        }

        private async Task RetryRadarSourcesAsync()
        {
            _radarRetryPending = true;
            try { await RefreshRadarSourcesAsync(); }
            finally { _radarRetryPending = false; }
        }

        private static string Db(double db) => db <= -119 ? "-∞" : db.ToString("0");
        private static double Seconds(long ticks) => ticks / (double)Stopwatch.Frequency;

        private void AddRadarEvents(List<SoundEvent> events)
        {
            bool shots = IsOn("Radar Show Shots"), steps = IsOn("Radar Show Steps"), other = IsOn("Radar Show Sounds");
            var shown = events.Where(e => e.Kind switch { SoundKind.Shot => shots, SoundKind.Step => steps, _ => other }).ToList();
            if (shown.Count == 0) return;
            _radarBlips.Add(shown);
            foreach (var e in shown)
            {
                switch (e.Kind)
                {
                    case SoundKind.Shot: _radarShots++; break;
                    case SoundKind.Step: _radarSteps++; break;
                    default: _radarOther++; break;
                }
                _radarRecent.Insert(0, e);
            }
            if (_radarRecent.Count > RadarRecentCount) _radarRecent.RemoveRange(RadarRecentCount, _radarRecent.Count - RadarRecentCount);
        }

        /// <summary>Draws the page's radar, the pop-out and the overlay, each only while it's shown.</summary>
        private void RenderRadarViews(long now = 0)
        {
            if (now == 0) now = Stopwatch.GetTimestamp();
            bool frontBack = RadarFrontBackKnown;
            var style = _radarStyle ??= BuildRadarStyle();
            string? message = RadarCentreMessage(now);
            if (_radarView != null && RadarPageShown)
            {
                _radarView.SetStyle(style, frontBack);
                _radarView.Render(_radarBlips.Items, now, message);
            }
            if (_radarPopout is { IsVisible: true } popout)
            {
                popout.View.SetStyle(style, frontBack);
                popout.View.Render(_radarBlips.Items, now, message);
            }
            if (_radarOverlay is { IsVisible: true } overlay)
            {
                overlay.View.SetStyle(style, frontBack);
                // No text over the game, but no live-looking sweep either while nothing is captured
                overlay.View.Render(_radarBlips.Items, now, _radarAudio.Running ? null : message);
            }
        }

        private string? RadarCentreMessage(long now)
        {
            if (!IsOn("Audio Radar")) return "Off · press Start to listen";
            if (!_radarSourcesListed) return "Looking for audio devices…";
            if (!_radarAudio.Running) return _radarAudio.Problem != null || _radarStartedKey == null ? "No audio" : "Starting…";
            if (Seconds(now - _radarLastLoud) > 4) return "Waiting for sound";
            return null;
        }

        /// <summary>The pill and line above the radar (and the pop-out's title bar). Redrawn at most 4 times a second.</summary>
        private void UpdateRadarStatus(bool force = false)
        {
            long now = Stopwatch.GetTimestamp();
            if (!force && Seconds(now - _radarStatusDrawn) < 0.25) return;
            _radarStatusDrawn = now;

            string pill, text;
            Color color;
            if (!IsOn("Audio Radar"))
            {
                (pill, color, text) = ("OFF", RadarDim, "Not listening");
            }
            else if (!_radarSourcesListed)
            {
                (pill, color, text) = ("STARTING", RadarAmber, "Looking for audio devices…");
            }
            else if (!_radarAudio.Running)
            {
                var source = ResolveRadarSource();
                if (source == null)
                {
                    string name = RadarDeviceSettings.SourceName ?? (RadarDeviceSettings.Loopback ? "An output device" : "An input device");
                    text = RadarDeviceSettings.SourceId != null
                        ? $"{name} isn't connected. It's used again once it's back, or pick another device"
                        : $"No {(RadarDeviceSettings.Loopback ? "output" : "input")} device found";
                    (pill, color) = ("NO DEVICE", RadarRed);
                }
                else if (_radarAudio.Problem != null)
                {
                    (pill, color, text) = ("ERROR", RadarRed, _radarAudio.Problem);
                }
                else
                {
                    (pill, color, text) = ("STARTING", RadarAmber, $"Opening {source.ShortName}…");
                }
            }
            else
            {
                string name = _radarAudio.Source?.ShortName ?? "Audio";
                text = $"{name} · {_radarAudio.FormatText}";
                if (!_radarAudio.FrontBackKnown) text += ": left and right only, front and back can't be told";
                if (_radarAudio.Problem != null)
                    (pill, color, text) = ("NO DIRECTION", RadarAmber, _radarAudio.Problem);
                else if (Seconds(now - _radarLastLoud) > 4)
                    (pill, color, text) = ("QUIET", RadarAmber, text + " · nothing above the noise floor");
                else
                    (pill, color) = ("LIVE", RadarGreen);
            }

            if (_radarPillText != null && _radarPill != null && _radarStatusText != null)
            {
                _radarPillText.Text = pill;
                _radarPillText.Foreground = Brush(color);
                _radarPill.Background = Brush(Color.FromArgb(0x26, color.R, color.G, color.B));
                _radarStatusText.Text = text;
                _radarStatusText.ToolTip = text;
            }
            _radarPopout?.SetStatus($"{pill.ToLowerInvariant() switch { "live" => "Live", var p => char.ToUpper(p[0]) + p[1..] }} · {text}", color);
        }

        private static SolidColorBrush Brush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        /// <summary>The recent sounds list, rebuilt when sounds arrive and once a second (for "2 s ago").</summary>
        private void UpdateRadarRecent(bool force = false)
        {
            if (_radarRecentList == null || _radarRecentEmpty == null || _radarCounts == null) return;
            long now = Stopwatch.GetTimestamp();
            if (!force && Seconds(now - _radarRecentDrawn) < 1) return;
            _radarRecentDrawn = now;

            _radarRecentEmpty.Visibility = _radarRecent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _radarCounts.Text = _radarShots + _radarSteps + _radarOther > 0
                ? $"Gunfire {_radarShots} · Steps {_radarSteps} · Other {_radarOther}"
                : "";
            var palette = (_radarStyle ??= BuildRadarStyle()).Palette;
            _radarRecentList.Children.Clear();
            foreach (var e in _radarRecent)
            {
                var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new Ellipse
                {
                    Width = 8, Height = 8, Fill = Brush(palette.ColorOf(e.Kind)),
                    HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center
                });
                var kind = MakeSmall(e.Kind switch { SoundKind.Shot => "Gunfire", SoundKind.Step => "Footstep", _ => "Sound" }, 12.5);
                kind.Foreground = Res<Brush>("UI.Text");
                Grid.SetColumn(kind, 1);
                row.Children.Add(kind);
                var where = MakeSmall($"{RadarDirection(e.AzimuthDeg, e.FrontBackKnown)} · {RadarDistance(e.Distance)}", 12.5);
                Grid.SetColumn(where, 2);
                row.Children.Add(where);
                double ago = Seconds(now - e.Timestamp);
                var when = MakeSmall(ago < 1 ? "now" : ago < 60 ? $"{ago:0} s ago" : $"{ago / 60:0} min ago", 12);
                Grid.SetColumn(when, 3);
                row.Children.Add(when);
                _radarRecentList.Children.Add(row);
            }
        }

        /// <summary>"front-right (40°)"; in stereo only left or right.</summary>
        private static string RadarDirection(double azimuth, bool frontBackKnown)
        {
            if (!frontBackKnown)
                return Math.Abs(azimuth) < 10 ? "centre" : azimuth < 0 ? $"left ({-azimuth:0}°)" : $"right ({azimuth:0}°)";
            string[] names = { "ahead", "front-right", "right", "behind-right", "behind", "behind-left", "left", "front-left" };
            double a = (azimuth % 360 + 360) % 360;
            int i = (int)Math.Round(a / 45) % 8;
            return $"{names[i]} ({azimuth:+0;-0;0}°)";
        }

        private static string RadarDistance(double distance) => distance < 0.34 ? "close" : distance < 0.67 ? "mid" : "far";

        private void UpdateRadarButtons()
        {
            if (_radarListenButton != null)
            {
                bool on = IsOn("Audio Radar");
                _radarListenButton.Content = on ? "Stop" : "Start";
                _radarListenButton.Style = Res<Style>(on ? "UI.GhostButton" : "UI.PrimaryButton");
            }
            if (_radarPopoutButton != null)
                _radarPopoutButton.Style = Res<Style>(_radarPopout != null ? "UI.PrimaryButton" : "UI.GhostButton");
            if (_radarOverlayButton != null)
                _radarOverlayButton.Style = Res<Style>(IsOn("Radar Overlay") ? "UI.PrimaryButton" : "UI.GhostButton");
        }

        #endregion

        #region Pop-out and overlay

        private void ToggleRadarPopout()
        {
            if (_radarPopout != null)
            {
                _radarPopout.Close();
                return;
            }
            try
            {
                var popout = new RadarPopoutWindow(IsOn("Radar Popout On Top"));
                popout.Closed += (_, _) =>
                {
                    _radarPopout = null;
                    UpdateRadarButtons();
                    EnsureRadarTimer();
                };
                _radarPopout = popout;
                popout.View.SetStyle(_radarStyle ??= BuildRadarStyle(), RadarFrontBackKnown);
                popout.Show();
                if (!IsOn("Audio Radar")) ClickRadarToggle("Audio Radar");
            }
            catch (Exception ex)
            {
                _radarPopout = null;
                global::Other.LogManager.Log(global::Other.LogManager.LogLevel.Error, $"The radar window couldn't be opened: {ex.Message}", true);
            }
            UpdateRadarButtons();
            UpdateRadarStatus(force: true);
            EnsureRadarTimer();
            RenderRadarViews();
        }

        private static RadarPlacement CurrentRadarPlacement() => new(
            RadarChoice("Radar Overlay Position", "Top right"),
            (int)Setting("Radar Overlay Size", 260), (int)Setting("Radar Overlay X", 24), (int)Setting("Radar Overlay Y", 24),
            Setting("Radar Overlay Opacity", 90) / 100);

        private void RadarOverlaySettingChanged()
        {
            if (_suppressDropdownSideEffects || _radarOverlay == null) return;
            UpdateRadarOverlay();
        }

        /// <summary>
        /// Shows, moves or hides the in-game radar (the switch, a placement setting, a config load, or start).
        /// <paramref name="switchedOn"/>: the switch was clicked, so listening starts too if it's off.
        /// </summary>
        private void UpdateRadarOverlay(bool switchedOn = false)
        {
            if (!IsOn("Radar Overlay"))
            {
                _radarOverlay?.Hide();
            }
            else
            {
                try
                {
                    var placement = CurrentRadarPlacement();
                    _radarOverlay ??= new RadarOverlayWindow(placement);
                    _radarOverlay.Apply(placement);
                    _radarOverlay.View.SetStyle(_radarStyle ??= BuildRadarStyle(), RadarFrontBackKnown);
                    if (!_radarOverlay.IsVisible) _radarOverlay.Show();
                    // Switched on by hand: listen too, or it would stay empty
                    if (switchedOn && _windowsReady && !IsOn("Audio Radar")) ClickRadarToggle("Audio Radar");
                }
                catch (Exception ex)
                {
                    global::Other.LogManager.Log(global::Other.LogManager.LogLevel.Error, $"The in-game radar couldn't be shown: {ex.Message}", true);
                }
            }
            UpdateRadarButtons();
            EnsureRadarTimer();
            RenderRadarViews();
        }

        /// <summary>After a config load: the detection, look and overlay settings may have changed. Also runs before the page exists.</summary>
        private void RefreshRadarFromSettings()
        {
            UpdateRadarSettings();
            if (_radarTimer == null) return;
            ApplyRadarStyle();
            UpdateRadarPresetButtons();
            UpdateRadarMeter();
            if (_radarOverlay != null) UpdateRadarOverlay();
        }

        /// <summary>At exit: stop listening and close the radar windows.</summary>
        private void CloseRadar()
        {
            _radarTimer?.Stop();
            try { SaveRadarCloseLevel(); } catch { }
            try { _radarAudio.Dispose(); } catch { }
            try { _radarPopout?.Close(); } catch { }
            try { _radarOverlay?.Close(); } catch { }
            _radarPopout = null;
            _radarOverlay = null;
            ThemeManager.ThemeChanged -= OnRadarThemeChanged;
        }

        #endregion
    }
}
