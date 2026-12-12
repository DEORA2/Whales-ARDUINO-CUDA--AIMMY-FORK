using Other;
using Visuality;
using Whales2.Other;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using RowState = Whales2.UILibrary.StepOverlay.RowState;
using BadgeMode = Whales2.UILibrary.StepOverlay.BadgeMode;

namespace Whales2
{
    /// <summary>
    /// "Install when I close Whales": downloads and checks the update now, keeps it in %LOCALAPPDATA%\Whales\update
    /// (Other/StagedUpdate.cs) and installs it when Whales closes, or at the next start when Whales was closed
    /// without that chance. The header's "Update ready" chip opens the ready screen.
    /// </summary>
    public partial class MainWindow
    {
        private bool _updateStaging;
        private CancellationTokenSource? _stageCts;
        private double _stageProgress;
        /// <summary>A checked update waiting to be installed (null when there's none).</summary>
        private StagedUpdateManifest? _stagedUpdate;
        private bool _exitInstallTried;

        private static string StageDir => StagedUpdate.DirFor(UpdateManager.AppDir);

        /// <summary>Window_Loaded: the "Update ready" chip for a kept update, then what's new after an update.</summary>
        private async Task UpdaterOnStartAsync()
        {
            LoadStagedUpdate();
            await ShowWhatsNewAfterUpdateAsync();
        }

        /// <summary>On start: shows the "Update ready" chip for a stage that still fits (the zip is re-hashed when it's installed).</summary>
        private void LoadStagedUpdate()
        {
            try
            {
                string dir = StageDir;
                if (!File.Exists(StagedUpdate.ManifestIn(dir)))
                {
                    _stagedUpdate = null;
                    return;
                }
                var problem = StagedUpdate.Validate(dir, StagedUpdate.CurrentEnvironment(), hash: false, out var manifest);
                _stagedUpdate = problem == StageProblem.None ? manifest : null;
                if (!StagedUpdate.KeepsStage(problem))
                {
                    StagedUpdate.Delete(dir);
                    LogManager.Log(LogManager.LogLevel.Info, $"Removed the update kept for later: {StagedUpdate.Describe(problem)}");
                }
            }
            catch (Exception ex)
            {
                _stagedUpdate = null;
                LogManager.Log(LogManager.LogLevel.Warning, $"Couldn't read the update kept for later: {ex.Message}");
            }
            finally
            {
                RefreshUpdateChip();
            }
        }

        /// <summary>The kept update is this release's update (not a switch), so there's nothing new to download.</summary>
        private bool StageHasUpdate(UpdateCheck check) =>
            _stagedUpdate is { IsSwitch: false } staged && check.LatestVersion is { } latest &&
            UpdateManager.CompareVersions(staged.ToVersion, latest) == 0;

        /// <summary>The kept update is the switch to the other build of this release.</summary>
        private bool StageHasSwitch(UpdateCheck check) =>
            _stagedUpdate is { IsSwitch: true } staged && staged.Build == OtherBuild && check.LatestVersion is { } latest &&
            UpdateManager.CompareVersions(staged.ToVersion, latest) == 0;

        #region Header chip

        private void RefreshUpdateChip()
        {
            if (UpdateChip == null) return;
            if (_updateStaging && !Upd.IsShown)
            {
                UpdateChipText.Text = $"Update {Math.Floor(_stageProgress * 100)}%";
                UpdateChip.ToolTip = "Downloading the update. Click to see it";
                UpdateChip.Visibility = Visibility.Visible;
            }
            else if (_stagedUpdate is { } staged && !_updateStaging)
            {
                UpdateChipText.Text = "Update ready";
                UpdateChip.ToolTip = (staged.IsSwitch ? $"The {staged.Build} build of v{staged.ToVersion}" : $"Whales v{staged.ToVersion}") +
                                     " installs when you close Whales. Click to restart and install it now, or to remove it";
                UpdateChip.Visibility = Visibility.Visible;
            }
            else UpdateChip.Visibility = Visibility.Collapsed;
        }

        private void UpdateChip_Click(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (_updateStaging || _updateInstalling) Upd.Show();
            else if (_stagedUpdate != null) RenderUpdateReady();
            RefreshUpdateChip();
        }

        #endregion

        #region Download now, install later

        /// <summary>Downloads and checks the picked build now, and keeps it to install when Whales closes.</summary>
        private async Task StageUpdateAsync(UpdateCheck check, string build, Action? back = null)
        {
            if (_updateInstalling || _updateStaging) return;
            back ??= () => RenderUpdateOffer(check, fromStart: false);
            var download = check.Builds.GetValueOrDefault(build);
            if (download == null) return;
            string latest = (check.LatestVersion ?? "").TrimStart('v', 'V');
            long size = download.Asset.Size;

            // The zip now, and its unpacked copy next to it when it's installed
            string dir = StageDir;
            long need = size * 5, free = UpdateManager.FreeSpace(StagedUpdate.Root);
            if (free < need)
            {
                Upd.ClearRows();
                ShowUpdateError("Not enough free space",
                    $"Keeping the update for later needs about {UpdateManager.FormatSize(need)} free on the drive of your AppData folder, and it has {UpdateManager.FormatSize(free)}. Free some space and try again.",
                    "Back", back);
                return;
            }

            _updateStaging = true;
            _stageProgress = 0;
            _stageCts = new CancellationTokenSource();
            var token = _stageCts.Token;
            bool isSwitch = download.Build != AppInfo.Build;

            Upd.Show();
            Upd.SetExtra(null);
            Upd.SetOverall(0);
            Upd.SetBadge("0%", BadgeMode.Progress);
            Upd.Title = isSwitch ? $"Getting the {download.Build} build ready" : $"Getting Whales v{latest} ready";
            Upd.Text = $"Downloading the {download.Build} build now. It installs when you close Whales; until then nothing changes. " +
                       "Hide this and keep using Whales while it downloads.";
            Upd.ClearRows();
            Upd.AddRow("download", "Download", UpdateManager.FormatSize(size), RowState.Waiting);
            Upd.AddRow("verify", "Check the download", "", RowState.Waiting);
            Upd.AddRow("keep", "Keep it for when you close Whales", "", RowState.Waiting);
            Upd.SetNote("", null);
            Upd.Footer = "Connecting…";
            Upd.SetButtons(("Hide", false, HideUpdateWhileStaging), ("Cancel", false, () => _stageCts?.Cancel()));

            string step = "download";
            try
            {
                // One stage per Whales folder: a new download replaces the update kept before
                StagedUpdate.Delete(dir);
                _stagedUpdate = null;
                Directory.CreateDirectory(dir);
                string zip = StagedUpdate.ZipIn(dir), partial = zip + ".part";

                Upd.SetRow("download", RowState.Active, "Connecting…");
                var progress = new Progress<DownloadProgress>(p =>
                {
                    if (!_updateStaging) return;
                    double fraction = p.Total > 0 ? Math.Clamp((double)p.Done / p.Total, 0, 1) : 0;
                    _stageProgress = fraction * 0.9;
                    Upd.SetOverall(_stageProgress);
                    Upd.SetRow("download", RowState.Active, $"{Math.Floor(fraction * 100)}%");
                    Upd.Footer = p.BytesPerSecond > 0
                        ? $"{UpdateManager.FormatSize(p.Done)} of {UpdateManager.FormatSize(p.Total)} · {UpdateManager.FormatSize((long)p.BytesPerSecond)}/s · {TimeLeft((p.Total - p.Done) / p.BytesPerSecond)}"
                        : $"{UpdateManager.FormatSize(p.Done)} of {UpdateManager.FormatSize(p.Total)}";
                    RefreshUpdateChip();
                });
                using (var updateManager = new UpdateManager())
                    await updateManager.DownloadAsync(download.Asset, partial, progress, token);
                Upd.SetRow("download", RowState.Done, UpdateManager.FormatSize(size));
                Upd.Footer = "";

                step = "verify";
                Upd.SetRow("verify", RowState.Active, "Checking…");
                var (verified, sha256) = await UpdateManager.VerifyAndHashAsync(download.Asset, partial, token);
                Upd.SetRow("verify", RowState.Done, verified);
                _stageProgress = 0.95;
                Upd.SetOverall(_stageProgress);

                step = "keep";
                Upd.SetRow("keep", RowState.Active, "Saving…");
                string appDir = UpdateManager.AppDir;
                var manifest = new StagedUpdateManifest(
                    AppDir: StagedUpdate.NormalizeDir(appDir),
                    FromVersion: AppInfo.Version,
                    FromBuild: AppInfo.Build,
                    ToVersion: latest,
                    Build: download.Build,
                    AppOnly: download.AppOnly,
                    OrtAtDownload: download.AppOnly ? UpdateManager.InstalledOrtVersion(appDir) : null,
                    AssetName: download.Asset.Name,
                    Size: size,
                    Sha256: sha256,
                    StagedUtc: DateTime.UtcNow);
                // The check that decides whether it's installed later must accept it now
                var problem = StagedUpdate.Check(manifest, StagedUpdate.CurrentEnvironment(), DateTime.UtcNow, Environment.ProcessId);
                if (problem != StageProblem.None) throw new InvalidOperationException(StagedUpdate.Describe(problem));
                token.ThrowIfCancellationRequested();
                File.Move(partial, zip, overwrite: true);
                StagedUpdate.Save(dir, manifest);
                _stagedUpdate = manifest;
                Upd.SetRow("keep", RowState.Done, "Ready");
                _stageProgress = 1;
                Upd.SetOverall(1);
                LogManager.Log(LogManager.LogLevel.Info, $"Kept v{latest}, {download.Build} build ({download.Asset.Name}) to install when Whales closes");

                _updateStaging = false;
                if (Upd.IsShown)
                {
                    await Task.Delay(600);   // let the ticks be seen
                    if (!_updateInstalling && !_updateStaging && _stagedUpdate == manifest) RenderUpdateReady();
                }
                else
                {
                    Upd.Close();
                    new NoticeBar(isSwitch
                        ? $"The {download.Build} build is ready: it installs when you close Whales."
                        : $"Whales v{latest} is ready: it installs when you close Whales.", 5000).Show();
                }
            }
            catch (OperationCanceledException)
            {
                StagedUpdate.Delete(dir);
                if (Upd.IsOpen)
                {
                    Upd.Show();
                    Upd.SetRow(step, RowState.Failed, "Cancelled");
                    ShowUpdateError("Download cancelled", "Nothing was kept.", "Back", back);
                }
            }
            catch (Exception ex)
            {
                StagedUpdate.Delete(dir);
                LogManager.Log(LogManager.LogLevel.Error, $"Keeping the update for later failed: {ex}");
                Upd.Show();
                Upd.SetRow(step, RowState.Failed, "Failed");
                ShowUpdateError("The download stopped", ex.Message + "\n\nNothing was kept.", "Try again", () => _ = StageUpdateAsync(check, build, back));
            }
            finally
            {
                _updateStaging = false;
                _stageCts?.Dispose();
                _stageCts = null;
                RefreshUpdateChip();
            }
        }

        private void HideUpdateWhileStaging()
        {
            Upd.Hide();
            RefreshUpdateChip();
        }

        /// <summary>The kept update: restart now to install it, or leave it for when Whales closes.</summary>
        private void RenderUpdateReady()
        {
            if (_stagedUpdate is not { } staged) return;
            Upd.Show();
            Upd.SetBadge("✓", BadgeMode.Done);
            Upd.Title = staged.IsSwitch ? $"The {staged.Build} build is ready" : $"Whales v{staged.ToVersion} is ready";
            Upd.Text = (staged.IsSwitch ? $"The {staged.Build} build of v{staged.ToVersion} is downloaded and checked. " : "It's downloaded and checked. ") +
                       "It installs when you close Whales, or restart now to install it straight away. Your models and settings are kept.";
            Upd.ClearRows();
            Upd.SetExtra(WhatsNewLink(staged.ToVersion));
            Upd.SetNote(_cudaSetupRunning ? "The CUDA setup that's running stops when Whales restarts; next time it carries on from where it was." : "", null);
            Upd.SetBar(null);
            Upd.Footer = $"{staged.Build} build · {UpdateManager.FormatSize(staged.Size)}";
            Upd.SetButtons(("Restart now", true, () => _ = InstallStagedUpdateNowAsync()),
                           ("Don't install", false, DiscardStagedUpdate),
                           ("Later", false, CloseUpdateOverlay));
            RefreshUpdateChip();
        }

        private void DiscardStagedUpdate()
        {
            if (_updateInstalling || _updateStaging) return;
            StagedUpdate.Delete(StageDir);
            _stagedUpdate = null;
            LogManager.Log(LogManager.LogLevel.Info, "Removed the update kept for later (Don't install)");
            RefreshUpdateChip();
            CloseUpdateOverlay();
        }

        /// <summary>
        /// Ready screen → Restart now, and "Restart Whales" after the CUDA or TensorRT setup: checks the kept zip
        /// again, unpacks it and restarts into it. Returns false when it didn't (<paramref name="quiet"/>: without
        /// showing why, the caller restarts Whales its own way).
        /// </summary>
        private async Task<bool> InstallStagedUpdateNowAsync(bool quiet = false)
        {
            if (_updateInstalling || _updateStaging || _stagedUpdate is not { } staged || UpdateManager.InstallScriptStarted) return false;
            string appDir = UpdateManager.AppDir;
            // One install from the stage at a time, and never over another Whales from this folder: its files can't be
            // replaced while it runs
            string? busy = !StageLock.TryTake(appDir) ? StagedUpdate.Describe(StageProblem.InstallUnderWay)
                : StagedUpdateInstaller.OtherWhalesRunning() ? "Another Whales from this folder is open, and its files can't be replaced while it runs. Close it, then try again."
                : null;
            if (busy != null)
            {
                StageLock.Release();
                LogManager.Log(LogManager.LogLevel.Warning, $"The update kept for later wasn't installed now: {busy}");
                if (!quiet)
                {
                    Upd.Show();
                    Upd.ClearRows();
                    ShowUpdateError("The update can't be installed right now", busy, "Try again", () => _ = InstallStagedUpdateNowAsync());
                }
                return false;
            }
            _updateInstalling = true;
            string dir = StageDir;
            bool started = false;

            Upd.Show();
            Upd.SetExtra(null);
            Upd.SetOverall(0);
            Upd.SetBadge("0%", BadgeMode.Progress);
            Upd.Title = staged.IsSwitch ? $"Switching to the {staged.Build} build" : $"Updating to Whales v{staged.ToVersion}";
            Upd.Text = "Installing the update you downloaded. Whales closes and starts again on its own when it's done.";
            Upd.ClearRows();
            Upd.AddRow("verify", "Check the download", "", RowState.Waiting);
            Upd.AddRow("unpack", "Unpack", "", RowState.Waiting);
            Upd.AddRow("install", "Install and restart", "", RowState.Waiting);
            Upd.SetNote("", null);
            Upd.Footer = "";
            // Nothing here is cancellable, and nothing is installed until the restart
            Upd.SetButtons();

            string step = "verify";
            try
            {
                Upd.SetRow("verify", RowState.Active, "Checking…");
                var env = StagedUpdate.CurrentEnvironment();
                var (problem, manifest) = await Task.Run(() =>
                {
                    var p = StagedUpdate.Validate(dir, env, hash: true, out var m);
                    return (p, m);
                });
                if (problem != StageProblem.None || manifest == null)
                {
                    if (!StagedUpdate.KeepsStage(problem)) StagedUpdate.Delete(dir);
                    _stagedUpdate = null;
                    RefreshUpdateChip();
                    Upd.SetRow("verify", RowState.Failed, "Can't be installed");
                    LogManager.Log(LogManager.LogLevel.Warning, $"The update kept for later can't be installed: {StagedUpdate.Describe(problem)}");
                    _updateInstalling = false;
                    if (quiet) Upd.Close();
                    else
                        ShowUpdateError("This update can't be installed", StagedUpdate.Describe(problem) + " Check for updates to get it again.",
                            "Check for updates", () => _ = CheckForUpdatesAsync(quiet: false));
                    return false;
                }
                Upd.SetRow("verify", RowState.Done, "SHA-256 matches");
                Upd.SetOverall(0.4);

                step = "unpack";
                Upd.SetRow("unpack", RowState.Active, "Unpacking…");
                var (source, stale, attempt) = await Task.Run(() => StagedUpdateInstaller.Prepare(dir, manifest));
                Upd.SetRow("unpack", RowState.Done, stale.Count > 0 ? $"Done · removes {stale.Count} {AppInfo.Build} files" : "Done");
                Upd.SetOverall(1);

                step = "install";
                Upd.SetRow("install", RowState.Active, "Restarting Whales…");
                Upd.Footer = "Whales closes now and starts again in a few seconds.";
                await Task.Delay(900);   // let the ticks be seen
                LogManager.Log(LogManager.LogLevel.Info, $"Installing the kept v{manifest.ToVersion}, {manifest.Build} build ({manifest.AssetName})" +
                                                         (stale.Count > 0 ? $", removing {string.Join(", ", stale)}" : ""));
                StagedUpdateInstaller.StartScript(dir, attempt, source, stale, restart: true);
                started = true;
                // Close normally so settings are saved; the script waits for this process to exit
                Application.Current.Shutdown();
                return true;
            }
            catch (Exception ex)
            {
                Upd.SetRow(step, RowState.Failed, "Failed");
                LogManager.Log(LogManager.LogLevel.Error, $"Installing the kept update failed: {ex}");
                _updateInstalling = false;
                if (quiet) Upd.Close();
                else ShowUpdateError("The update stopped", ex.Message + "\n\nNothing was installed.", "Try again", () => _ = InstallStagedUpdateNowAsync());
                return false;
            }
            finally
            {
                _updateInstalling = false;
                if (!started)
                {
                    StageLock.Release();
                    // This Whales stays open: a Whales that was opened meanwhile and asked to be started isn't needed
                    StagedUpdate.TakeStartRequest(appDir);
                }
            }
        }

        /// <summary>
        /// Window_Closing, after the settings are saved: installs the kept update once Whales has closed (without
        /// starting it again). It re-checks and unpacks the zip first, a few seconds for a full zip, so the window is
        /// hidden before that instead of hanging on screen.
        /// </summary>
        private void InstallStagedUpdateOnExit()
        {
            if (_exitInstallTried) return;
            _exitInstallTried = true;
            // A download for later that's still running when Whales closes keeps nothing
            if (_updateStaging) _stageCts?.Cancel();
            if (_updateStaging || _updateInstalling || UpdateManager.InstallScriptStarted) return;
            if (!File.Exists(StagedUpdate.ManifestIn(StageDir))) return;
            try { Hide(); } catch (InvalidOperationException) { }
            StagedUpdateInstaller.InstallOnExit(message => LogManager.Log(LogManager.LogLevel.Info, message));
        }

        #endregion

        /// <summary>"What's new in v…" under the build cards and on the ready screen: the release notes, in Whales.</summary>
        private TextBlock WhatsNewLink(string version)
        {
            version = version.TrimStart('v', 'V');
            var link = new Hyperlink(new Run($"What's new in v{version}")) { TextDecorations = null, Cursor = Cursors.Hand };
            link.SetResourceReference(TextElement.ForegroundProperty, "ThemeColor");
            link.MouseEnter += (_, _) => link.TextDecorations = TextDecorations.Underline;
            link.MouseLeave += (_, _) => link.TextDecorations = null;
            link.Click += (_, _) => OpenChangelogFromUpdater(version, keepUpdate: true);
            var text = MakeSmall("", 13);
            text.Inlines.Add(link);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            text.Margin = new Thickness(0, 12, 0, 0);
            return text;
        }

        /// <summary>The build cards with the "What's new" link under them.</summary>
        private StackPanel WithWhatsNew(UIElement content, string version)
        {
            var stack = new StackPanel();
            stack.Children.Add(content);
            stack.Children.Add(WhatsNewLink(version));
            return stack;
        }
    }
}
