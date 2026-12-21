using Other;
using Whales2.Other;
using Whales2.UILibrary;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Ellipse = System.Windows.Shapes.Ellipse;
using Shape = System.Windows.Shapes.Shape;
using IOPath = System.IO.Path;
using RowState = Whales2.UILibrary.StepOverlay.RowState;
using BadgeMode = Whales2.UILibrary.StepOverlay.BadgeMode;

namespace Whales2
{
    /// <summary>
    /// The updater's animated window (the same card as the CUDA setup). Every update offer asks which build to
    /// install, CUDA or DirectML, with the installed one picked; then it downloads, checks, unpacks and restarts,
    /// or keeps it to install when Whales closes (MainWindow.UpdateLater.cs). The work itself is in Other/UpdateManager.cs.
    /// </summary>
    public partial class MainWindow
    {
        private StepOverlay? _updateUi;
        private StepOverlay Upd => _updateUi ??= new StepOverlay(this, () => (Panel)Content);

        private bool _updateChecking, _updateCheckQuiet, _updateCheckFromStart, _updateCheckIsSwitch, _updateInstalling;
        private CancellationTokenSource? _updateCts;
        private string _updateChoice = AppInfo.Build;
        private readonly Dictionary<string, (Border card, Ellipse ring, Ellipse dot)> _updateCards = new();

        private static readonly Dictionary<string, string> BuildBlurb = new()
        {
            [ReleaseBuilds.Cuda] = "For NVIDIA graphics cards. Runs on CUDA 13 and cuDNN 9, which Whales can set up for you.",
            [ReleaseBuilds.DirectML] = "For any DirectX 12 graphics card: NVIDIA, AMD or Intel. Nothing extra to install.",
        };

        /// <summary>Settings / About → Check for updates (<paramref name="quiet"/> false), and the check on start (quiet).</summary>
        internal Task CheckForUpdatesAsync(bool quiet) => StartCheckAsync(isSwitch: false, quiet);

        /// <summary>
        /// Performance → Switch build (and the DirectML Engine screen): installs the other build (CUDA or DirectML) of the
        /// latest release in place of this one, in the same window as updates.
        /// </summary>
        internal Task SwitchBuildAsync() => StartCheckAsync(isSwitch: true, quiet: false);

        private static string OtherBuild => AppInfo.Build == ReleaseBuilds.Cuda ? ReleaseBuilds.DirectML : ReleaseBuilds.Cuda;

        private static string CheckingText(bool isSwitch) => isSwitch
            ? "Looking at the latest release on GitHub for the " + OtherBuild + " build…"
            : "Looking at the latest release on GitHub…";

        /// <summary>
        /// One check of the latest release at a time. What it shows when it's done depends on the last request: an
        /// update check or a switch, and whether anyone is waiting for it. Nobody is waiting for the check on start, or
        /// for a check whose window was closed: those only speak up for an update, and never over a window that's open.
        /// </summary>
        private async Task StartCheckAsync(bool isSwitch, bool quiet)
        {
            if (_updateInstalling || _updateStaging)
            {
                // A download for later carries on hidden: only someone asking brings it back
                if (_updateInstalling || !quiet) Upd.Show();
                RefreshUpdateChip();
                return;
            }
            if (_updateChecking)
            {
                // A check is already on its way: let it answer this request instead of starting another
                if (!quiet)
                {
                    _updateCheckQuiet = false;
                    _updateCheckFromStart = false;
                    _updateCheckIsSwitch = isSwitch;
                    RenderUpdateChecking(CheckingText(isSwitch));
                }
                return;
            }

            _updateChecking = true;
            _updateCheckQuiet = quiet;
            _updateCheckFromStart = quiet;
            _updateCheckIsSwitch = isSwitch;
            if (!quiet) RenderUpdateChecking(CheckingText(isSwitch));

            UpdateCheck result;
            try
            {
                using var updateManager = new UpdateManager();
                result = await updateManager.CheckAsync(AppInfo.Version);
            }
            catch (Exception ex)
            {
                result = new UpdateCheck(UpdateCheckOutcome.Failed, AppInfo.Version, null, null, new Dictionary<string, BuildDownload?>(), ex.Message);
            }
            finally
            {
                _updateChecking = false;
            }

            if (result.Outcome == UpdateCheckOutcome.Failed)
                LogManager.Log(LogManager.LogLevel.Warning, $"Couldn't check for updates: {result.Error}");
            if (_updateInstalling || _updateStaging) return;   // never replace an install or a download that's under way

            if (_updateCheckQuiet)
            {
                // An update that's already downloaded for later has its "Update ready" chip: no need to offer it again
                if (!_updateCheckIsSwitch && result.Outcome == UpdateCheckOutcome.Available && !Upd.IsOpen && !StageHasUpdate(result))
                    RenderUpdateOffer(result, fromStart: _updateCheckFromStart);
                return;
            }
            if (_updateCheckIsSwitch) ShowSwitchResult(result);
            else ShowCheckResult(result);
        }

        private void ShowCheckResult(UpdateCheck result)
        {
            switch (result.Outcome)
            {
                case UpdateCheckOutcome.Available:
                    if (StageHasUpdate(result)) RenderUpdateReady();
                    else RenderUpdateOffer(result, fromStart: false);
                    break;
                case UpdateCheckOutcome.UpToDate:
                    RenderUpdateUpToDate(result);
                    break;
                case UpdateCheckOutcome.Newer:
                    RenderUpdateNewer(result);
                    break;
                default:
                    Upd.Show();
                    Upd.ClearRows();
                    Upd.SetExtra(null);
                    ShowUpdateError("Couldn't check for updates", result.Error ?? "Unknown error.",
                        "Try again", () => _ = CheckForUpdatesAsync(quiet: false));
                    break;
            }
        }

        private void ShowSwitchResult(UpdateCheck result)
        {
            if (result.Outcome == UpdateCheckOutcome.Failed && result.Builds.Count == 0)
            {
                Upd.Show();
                Upd.ClearRows();
                ShowUpdateError("Couldn't look at the latest release", result.Error ?? "Unknown error.", "Try again", () => _ = SwitchBuildAsync());
                return;
            }
            if (result.Builds.GetValueOrDefault(OtherBuild) == null)
            {
                Upd.Show();
                Upd.ClearRows();
                ShowUpdateError($"No {OtherBuild} build to switch to",
                    $"The latest release ({result.LatestVersion}) doesn't have the {OtherBuild} build, so there's nothing to switch to yet.");
                return;
            }
            if (StageHasSwitch(result)) RenderUpdateReady();
            else RenderSwitchBuild(result);
        }

        #region Screens

        private void RenderSwitchBuild(UpdateCheck check)
        {
            string latest = (check.LatestVersion ?? "").TrimStart('v', 'V');
            int comparison = UpdateManager.CompareVersions(AppInfo.Version, latest);
            _updateChoice = OtherBuild;

            Upd.Show();
            Upd.SetBadge(OtherBuild == ReleaseBuilds.DirectML ? "DX12" : "CUDA", BadgeMode.Info);
            Upd.Title = $"Switch to the {OtherBuild} build";
            string what = comparison == 0
                ? $"This installs the {OtherBuild} build of the same version in its place."
                : comparison < 0
                    ? $"This installs the {OtherBuild} build of v{latest}, the latest release, so it also updates you."
                    : $"The latest release, v{latest}, is older than yours: this installs its {OtherBuild} build.";
            Upd.Text = $"You have v{AppInfo.Version}, the {AppInfo.Build} build. {what} " +
                       "Your models and settings are kept, and Whales restarts on its own when it's done.";
            Upd.ClearRows();
            Upd.SetExtra(WithWhatsNew(BuildChoice(check, fromStart: false, lockInstalled: true), latest));
            Upd.SetBar(null);
            RefreshUpdateChoice(check, fromStart: false);

            Upd.SetButtons(
                ($"Switch to {OtherBuild}", true, () => _ = RunUpdateAsync(check, OtherBuild, back: () => RenderSwitchBuild(check))),
                ("Install when I close Whales", false, () => _ = StageUpdateAsync(check, OtherBuild, back: () => RenderSwitchBuild(check))),
                ("Not now", false, CloseUpdateOverlay));
        }

        private void RenderUpdateChecking(string? text = null)
        {
            Upd.Show();
            Upd.SetOverall(0);
            Upd.SetBadge("", BadgeMode.Progress);
            Upd.Title = "Checking for updates";
            Upd.Text = text ?? "Looking at the latest release on GitHub…";
            Upd.ClearRows();
            Upd.SetExtra(null);
            Upd.SetNote("", null);
            Upd.SetBar(null);
            Upd.Footer = $"You have v{AppInfo.Version}, {AppInfo.Build} build";
            Upd.SetButtons(("Close", false, CloseUpdateOverlay));
        }

        private void RenderUpdateUpToDate(UpdateCheck check)
        {
            Upd.Show();
            Upd.SetBadge("✓", BadgeMode.Done);
            Upd.Title = "You're up to date";
            Upd.Text = $"Whales v{AppInfo.Version} ({AppInfo.Build} build) is the latest release.";
            Upd.ClearRows();
            Upd.SetExtra(null);
            Upd.SetNote("", null);
            Upd.SetBar(null);
            Upd.Footer = "";
            var buttons = new List<(string, bool, Action)>();
            buttons.Add(("What's new", false, () => OpenChangelogFromUpdater(AppInfo.Version, keepUpdate: false)));
            buttons.Add(("Close", true, CloseUpdateOverlay));
            Upd.SetButtons(buttons.ToArray());
        }

        private void RenderUpdateNewer(UpdateCheck check)
        {
            Upd.Show();
            Upd.SetBadge("✓", BadgeMode.Info);
            Upd.Title = "You're ahead of the latest release";
            Upd.Text = $"You have v{AppInfo.Version} ({AppInfo.Build} build); the latest release is {check.LatestVersion}.";
            Upd.ClearRows();
            Upd.SetExtra(null);
            Upd.SetNote("", null);
            Upd.SetBar(null);
            Upd.Footer = "";
            Upd.SetButtons(("Close", true, CloseUpdateOverlay));
        }

        private void RenderUpdateOffer(UpdateCheck check, bool fromStart)
        {
            string latest = (check.LatestVersion ?? "").TrimStart('v', 'V');
            // The installed build is picked when the release has it
            _updateChoice = check.Builds.GetValueOrDefault(AppInfo.Build) != null
                ? AppInfo.Build
                : check.Builds.First(b => b.Value != null).Key;

            Upd.Show();
            Upd.SetBadge(latest.Length is > 0 and <= 7 ? latest : "NEW", BadgeMode.Info);
            Upd.Title = $"Whales v{latest} is out";
            Upd.Text = $"You have v{AppInfo.Version}, the {AppInfo.Build} build. Pick the build to install. " +
                       "Your models and settings are kept, and Whales restarts on its own when it's done.";
            Upd.ClearRows();
            Upd.SetExtra(WithWhatsNew(BuildChoice(check, fromStart), latest));
            Upd.SetBar(null);
            RefreshUpdateChoice(check, fromStart);

            Upd.SetButtons(
                ("Update", true, () => _ = RunUpdateAsync(check, _updateChoice)),
                ("Install when I close Whales", false, () => _ = StageUpdateAsync(check, _updateChoice)),
                ("Not now", false, CloseUpdateOverlay));
        }

        /// <summary>The two build cards side by side. <paramref name="lockInstalled"/>: the installed build can't be picked (Switch build).</summary>
        private Grid BuildChoice(UpdateCheck check, bool fromStart, bool lockInstalled = false)
        {
            _updateCards.Clear();
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            int column = 0;
            foreach (var build in ReleaseBuilds.All)
            {
                var card = BuildCard(build, check.Builds.GetValueOrDefault(build), () =>
                {
                    _updateChoice = build;
                    RefreshUpdateChoice(check, fromStart);
                }, locked: lockInstalled && build == AppInfo.Build);
                Grid.SetColumn(card, column);
                grid.Children.Add(card);
                column += 2;
            }
            return grid;
        }

        private Button BuildCard(string build, BuildDownload? download, Action select, bool locked = false)
        {
            bool available = download != null && !locked;
            bool installed = build == AppInfo.Build;

            var ring = new Ellipse { Width = 18, Height = 18, StrokeThickness = 2, Stroke = Res<Brush>("UI.Box") };
            var dot = new Ellipse
            {
                Width = 8, Height = 8, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(0, 0)
            };
            dot.SetResourceReference(Shape.FillProperty, "ThemeColor");
            var radio = new Grid { Width = 18, Height = 18, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            radio.Children.Add(ring);
            radio.Children.Add(dot);

            var name = new TextBlock
            {
                Text = build, FontFamily = Res<FontFamily>("UIHeadFont"), FontSize = 17, FontWeight = FontWeights.SemiBold,
                Foreground = Res<Brush>("UI.Text"), VerticalAlignment = VerticalAlignment.Center
            };
            var header = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 8) };
            header.Children.Add(radio);
            header.Children.Add(name);
            if (installed)
            {
                var tag = new Border
                {
                    CornerRadius = new CornerRadius(8), Background = Res<Brush>("UI.Box"), Padding = new Thickness(7, 1, 7, 2),
                    VerticalAlignment = VerticalAlignment.Center, Child = MakeSmall("Installed", 10.5)
                };
                DockPanel.SetDock(tag, Dock.Right);
                header.Children.Add(tag);
            }

            var blurb = MakeSmall(BuildBlurb[build], 12);
            blurb.TextWrapping = TextWrapping.Wrap;
            blurb.Margin = new Thickness(0, 0, 0, 10);

            string sizeText = locked ? "You have this build"
                : download == null ? "Not in this release"
                : download.AppOnly ? $"{UpdateManager.FormatSize(download.Asset.Size)} download"
                : $"{UpdateManager.FormatSize(download.Asset.Size)} download, whole build";
            var size = MakeSmall(sizeText, 12);
            size.FontWeight = FontWeights.SemiBold;
            if (available) size.Foreground = Res<Brush>("UI.Text");

            var stack = new StackPanel();
            stack.Children.Add(header);
            stack.Children.Add(blurb);
            stack.Children.Add(size);

            var card = new Border
            {
                CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1.5), Padding = new Thickness(14, 12, 14, 12),
                Background = Res<Brush>("UI.KeyBg"), BorderBrush = Res<Brush>("UI.Box"), Child = stack, SnapsToDevicePixels = true
            };

            // Its own style: the app's default button style (MaterialDesign) would force it to 32 px high
            var button = new Button
            {
                Style = new Style(typeof(Button)), Content = card, Template = PlainButtonTemplate(), IsEnabled = available, Opacity = available ? 1 : 0.45,
                Cursor = available ? Cursors.Hand : Cursors.Arrow, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            AutomationProperties.SetName(button, $"{build} build");
            button.Click += (_, _) => select();
            button.MouseEnter += (_, _) => { if (_updateChoice != build) card.BorderBrush = Res<Brush>("UI.TextDim"); };
            button.MouseLeave += (_, _) => { if (_updateChoice != build) card.BorderBrush = Res<Brush>("UI.Box"); };
            _updateCards[build] = (card, ring, dot);
            return button;
        }

        private static ControlTemplate PlainButtonTemplate() =>
            new(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };

        /// <summary>Shows which card is picked, and the footer and note for that pick.</summary>
        private void RefreshUpdateChoice(UpdateCheck check, bool fromStart)
        {
            foreach (var (build, (card, ring, dot)) in _updateCards)
            {
                bool picked = build == _updateChoice;
                if (picked)
                {
                    card.SetResourceReference(Border.BorderBrushProperty, "ThemeColor");
                    ring.SetResourceReference(Shape.StrokeProperty, "ThemeColor");
                    var tint = (FindResource("ThemeColor") as SolidColorBrush)?.Color ?? Colors.Crimson;
                    card.Background = new SolidColorBrush(Color.FromArgb(0x1C, tint.R, tint.G, tint.B));
                }
                else
                {
                    card.BorderBrush = Res<Brush>("UI.Box");
                    ring.Stroke = Res<Brush>("UI.Box");
                    card.Background = Res<Brush>("UI.KeyBg");
                }
                var scale = (ScaleTransform)dot.RenderTransform;
                double to = picked ? 1 : 0;
                if (Math.Abs(scale.ScaleX - to) > 0.01 || scale.HasAnimatedProperties)
                {
                    var pop = StepOverlay.Fps30(new DoubleAnimation(to, TimeSpan.FromMilliseconds(picked ? 300 : 150))
                    { EasingFunction = picked ? new BackEase { Amplitude = 0.6, EasingMode = EasingMode.EaseOut } : null });
                    scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
                    scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
                }
            }

            var download = check.Builds.GetValueOrDefault(_updateChoice);
            Upd.Footer = download == null ? "" : $"{_updateChoice} build · {UpdateManager.FormatSize(download.Asset.Size)}";

            var notes = new List<string>();
            if (_updateChoice != AppInfo.Build)
                notes.Add(_updateChoice == ReleaseBuilds.Cuda
                    ? "Switches to the CUDA build. After the restart Whales looks for CUDA 13 and cuDNN 9, and offers to download them if they're missing."
                    : "Switches to the DirectML build. The CUDA build's ONNX Runtime files are removed from the Whales folder.");
            if (_cudaSetupRunning)
                notes.Add("The CUDA setup that's running stops when Whales restarts; next time it carries on from where it was.");
            if (fromStart)
                notes.Add("You can turn off this check in Settings.");
            Upd.SetNote(string.Join("\n", notes), null);
        }

        private void ShowUpdateError(string title, string text, string? retryLabel = null, Action? retry = null)
        {
            Upd.SetBadge("!", BadgeMode.Warning);
            Upd.Title = title;
            Upd.Text = text;
            Upd.SetExtra(null);
            Upd.SetNote("", null);
            Upd.SetBar(null);
            Upd.Footer = "";
            var buttons = new List<(string, bool, Action)>();
            if (retry != null) buttons.Add((retryLabel ?? "Try again", true, retry));
            buttons.Add(("Close", retry == null, CloseUpdateOverlay));
            Upd.SetButtons(buttons.ToArray());
        }

        private void CloseUpdateOverlay()
        {
            if (_updateInstalling) return;   // nothing to close into while files are being swapped
            if (_updateStaging)
            {
                // The download for later carries on: the header chip shows it and opens this again
                HideUpdateWhileStaging();
                return;
            }
            if (_updateChecking) _updateCheckQuiet = true;   // closed while checking: only come back for an update
            Upd.Close();
        }

        #endregion

        #region Installing

        /// <param name="build">The build to install, fixed when the button is clicked (a retry installs the same one).</param>
        /// <param name="back">Where "Back" goes after a cancel or a space problem (the update offer by default).</param>
        private async Task RunUpdateAsync(UpdateCheck check, string build, Action? back = null)
        {
            if (_updateInstalling || _updateStaging) return;
            back ??= () => RenderUpdateOffer(check, fromStart: false);
            var download = check.Builds.GetValueOrDefault(build);
            if (download == null) return;
            string latest = (check.LatestVersion ?? "").TrimStart('v', 'V');
            long size = download.Asset.Size;

            // The zip plus its unpacked copy in TEMP
            long need = size * 5, free = UpdateManager.FreeSpace(IOPath.GetTempPath());
            if (free < need)
            {
                Upd.ClearRows();
                ShowUpdateError("Not enough free space",
                    $"The update needs about {UpdateManager.FormatSize(need)} free on the drive of your TEMP folder, and it has {UpdateManager.FormatSize(free)}. Free some space and try again.",
                    "Back", back);
                return;
            }

            _updateInstalling = true;
            _updateCts = new CancellationTokenSource();
            var token = _updateCts.Token;

            Upd.Show();
            Upd.SetExtra(null);
            Upd.SetOverall(0);
            Upd.SetBadge("0%", BadgeMode.Progress);
            int comparison = UpdateManager.CompareVersions(AppInfo.Version, latest);
            Upd.Title = download.Build != AppInfo.Build
                ? $"Switching to the {download.Build} build" + (comparison == 0 ? "" : $" of v{latest}")
                : $"Updating to Whales v{latest}";
            Upd.Text = $"Getting the {download.Build} build. Whales closes and starts again on its own when it's done.";
            Upd.ClearRows();
            Upd.AddRow("download", "Download", UpdateManager.FormatSize(size), RowState.Waiting);
            Upd.AddRow("verify", "Check the download", "", RowState.Waiting);
            Upd.AddRow("unpack", "Unpack", "", RowState.Waiting);
            Upd.AddRow("install", "Install and restart", "", RowState.Waiting);
            Upd.SetNote("", null);
            Upd.Footer = "Connecting…";
            Upd.SetButtons(("Cancel", false, () => _updateCts?.Cancel()));

            string step = "download";
            try
            {
                Upd.SetRow("download", RowState.Active, "Connecting…");
                var progress = new Progress<DownloadProgress>(p =>
                {
                    if (!_updateInstalling) return;
                    double fraction = p.Total > 0 ? Math.Clamp((double)p.Done / p.Total, 0, 1) : 0;
                    Upd.SetOverall(fraction * 0.85);
                    Upd.SetRow("download", RowState.Active, $"{Math.Floor(fraction * 100)}%");
                    Upd.Footer = p.BytesPerSecond > 0
                        ? $"{UpdateManager.FormatSize(p.Done)} of {UpdateManager.FormatSize(p.Total)} · {UpdateManager.FormatSize((long)p.BytesPerSecond)}/s · {TimeLeft((p.Total - p.Done) / p.BytesPerSecond)}"
                        : $"{UpdateManager.FormatSize(p.Done)} of {UpdateManager.FormatSize(p.Total)}";
                });
                using (var updateManager = new UpdateManager())
                    await updateManager.DownloadAsync(download.Asset, UpdateManager.ZipPath, progress, token);
                Upd.SetRow("download", RowState.Done, UpdateManager.FormatSize(size));
                Upd.Footer = "";

                step = "verify";
                Upd.SetRow("verify", RowState.Active, "Checking…");
                string verified = await UpdateManager.VerifyAsync(download.Asset, UpdateManager.ZipPath, token);
                Upd.SetRow("verify", RowState.Done, verified);
                Upd.SetOverall(0.9);

                // Unpacking isn't cancellable, and nothing is installed until the restart
                Upd.SetButtons();
                step = "unpack";
                Upd.SetRow("unpack", RowState.Active, "Unpacking…");
                string source = await UpdateManager.UnpackAsync(UpdateManager.ZipPath, UpdateManager.ExtractPath, download);
                var stale = download.Build != AppInfo.Build
                    ? await Task.Run(() => ReleaseBuilds.StaleOnSwitch(UpdateManager.AppDir, source))
                    : new List<string>();
                Upd.SetRow("unpack", RowState.Done, stale.Count > 0 ? $"Done · removes {stale.Count} {AppInfo.Build} files" : "Done");
                Upd.SetOverall(1);

                step = "install";
                Upd.SetRow("install", RowState.Active, "Restarting Whales…");
                Upd.Footer = "Whales closes now and starts again in a few seconds.";
                await Task.Delay(900);   // let the ticks be seen
                LogManager.Log(LogManager.LogLevel.Info, $"Installing v{latest}, {download.Build} build ({download.Asset.Name})" +
                                                         (stale.Count > 0 ? $", removing {string.Join(", ", stale)}" : ""));
                UpdateManager.InstallAndRestart(source, stale);
            }
            catch (OperationCanceledException)
            {
                _ = Task.Run(UpdateManager.CleanTemp);
                Upd.SetRow(step, RowState.Failed, "Cancelled");
                ShowUpdateError("Update cancelled", "Nothing was installed.", "Back", back);
            }
            catch (Exception ex)
            {
                _ = Task.Run(UpdateManager.CleanTemp);
                Upd.SetRow(step, RowState.Failed, "Failed");
                LogManager.Log(LogManager.LogLevel.Error, $"Update failed: {ex}");
                ShowUpdateError("The update stopped", ex.Message + "\n\nNothing was installed.", "Try again", () => _ = RunUpdateAsync(check, build, back));
            }
            finally
            {
                _updateInstalling = false;
                _updateCts?.Dispose();
                _updateCts = null;
            }
        }

        #endregion
    }
}
