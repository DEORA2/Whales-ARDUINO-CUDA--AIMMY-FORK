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
    /// install, CUDA or DirectML, with the installed one picked; then it downloads, checks, unpacks and restarts.
    /// The work itself is in Other/UpdateManager.cs.
    /// </summary>
    public partial class MainWindow
    {
        private StepOverlay? _updateUi;
        private StepOverlay Upd => _updateUi ??= new StepOverlay(this, () => (Panel)Content);

        private bool _updateChecking, _updateCheckQuiet, _updateInstalling;
        private CancellationTokenSource? _updateCts;
        private string _updateChoice = AppInfo.Build;
        private readonly Dictionary<string, (Border card, Ellipse ring, Ellipse dot)> _updateCards = new();

        private static readonly Dictionary<string, string> BuildBlurb = new()
        {
            [ReleaseBuilds.Cuda] = "For NVIDIA graphics cards. Runs on CUDA 12 and cuDNN 9, which Whales can set up for you.",
            [ReleaseBuilds.DirectML] = "For any DirectX 12 graphics card: NVIDIA, AMD or Intel. Nothing extra to install.",
        };

        /// <summary>
        /// Settings / About → Check for updates (<paramref name="quiet"/> false), and the check on start (quiet:
        /// says nothing unless there is an update).
        /// </summary>
        internal async Task CheckForUpdatesAsync(bool quiet)
        {
            if (_updateInstalling)
            {
                Upd.Show();
                return;
            }
            if (_updateChecking)
            {
                // A quiet check is running and the user asked: show this one instead of starting another
                if (!quiet && _updateCheckQuiet)
                {
                    _updateCheckQuiet = false;
                    RenderUpdateChecking();
                }
                return;
            }

            _updateChecking = true;
            _updateCheckQuiet = quiet;
            if (!quiet) RenderUpdateChecking();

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

            bool silent = _updateCheckQuiet;
            switch (result.Outcome)
            {
                case UpdateCheckOutcome.Available:
                    RenderUpdateOffer(result, fromStart: silent);
                    break;
                case UpdateCheckOutcome.UpToDate:
                    if (!silent) RenderUpdateUpToDate(result);
                    break;
                case UpdateCheckOutcome.Newer:
                    if (!silent) RenderUpdateNewer(result);
                    break;
                default:
                    LogManager.Log(LogManager.LogLevel.Warning, $"Couldn't check for updates: {result.Error}");
                    if (!silent)
                    {
                        Upd.Show();
                        Upd.ClearRows();
                        Upd.SetExtra(null);
                        ShowUpdateError("Couldn't check for updates", result.Error ?? "Unknown error.",
                            "Try again", () => _ = CheckForUpdatesAsync(quiet: false));
                    }
                    break;
            }
        }

        #region Screens

        private void RenderUpdateChecking()
        {
            Upd.Show();
            Upd.SetOverall(0);
            Upd.SetBadge("", BadgeMode.Progress);
            Upd.Title = "Checking for updates";
            Upd.Text = "Looking at the latest release on GitHub…";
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
            if (check.ReleaseUrl is { } url) buttons.Add(("What's new", false, () => OpenUrl(url)));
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
            Upd.SetExtra(BuildChoice(check, fromStart));
            Upd.SetBar(null);
            RefreshUpdateChoice(check, fromStart);

            var buttons = new List<(string, bool, Action)> { ("Update", true, () => _ = RunUpdateAsync(check)) };
            if (check.ReleaseUrl is { } url) buttons.Add(("What's new", false, () => OpenUrl(url)));
            buttons.Add(("Not now", false, CloseUpdateOverlay));
            Upd.SetButtons(buttons.ToArray());
        }

        /// <summary>The two build cards side by side.</summary>
        private Grid BuildChoice(UpdateCheck check, bool fromStart)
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
                });
                Grid.SetColumn(card, column);
                grid.Children.Add(card);
                column += 2;
            }
            return grid;
        }

        private Button BuildCard(string build, BuildDownload? download, Action select)
        {
            bool available = download != null;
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

            string sizeText = download == null ? "Not in this release"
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
                    ? "Switches to the CUDA build. After the restart Whales looks for CUDA 12 and cuDNN 9, and offers to download them if they're missing."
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
            if (_updateChecking) _updateCheckQuiet = true;   // closed while checking: only come back for an update
            Upd.Close();
        }

        #endregion

        #region Installing

        private async Task RunUpdateAsync(UpdateCheck check)
        {
            if (_updateInstalling) return;
            var download = check.Builds.GetValueOrDefault(_updateChoice);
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
                    "Back", () => RenderUpdateOffer(check, fromStart: false));
                return;
            }

            _updateInstalling = true;
            _updateCts = new CancellationTokenSource();
            var token = _updateCts.Token;

            Upd.Show();
            Upd.SetExtra(null);
            Upd.SetOverall(0);
            Upd.SetBadge("0%", BadgeMode.Progress);
            Upd.Title = $"Updating to Whales v{latest}";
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
                ShowUpdateError("Update cancelled", "Nothing was installed.", "Back", () => RenderUpdateOffer(check, fromStart: false));
            }
            catch (Exception ex)
            {
                _ = Task.Run(UpdateManager.CleanTemp);
                Upd.SetRow(step, RowState.Failed, "Failed");
                LogManager.Log(LogManager.LogLevel.Error, $"Update failed: {ex}");
                ShowUpdateError("The update stopped", ex.Message + "\n\nNothing was installed.", "Try again", () => _ = RunUpdateAsync(check));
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
