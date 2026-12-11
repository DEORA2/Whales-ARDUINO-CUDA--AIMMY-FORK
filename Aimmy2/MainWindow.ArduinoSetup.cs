using Other;
using Whales2.MouseMovementLibraries.SketchBuilder;
using Whales2.UILibrary;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using RowState = Whales2.UILibrary.StepOverlay.RowState;
using BadgeMode = Whales2.UILibrary.StepOverlay.BadgeMode;

namespace Whales2
{
    /// <summary>
    /// The animated window (the same card as the CUDA setup) that sets up the Arduino IDE when no Arduino software is on
    /// the PC: the latest version from Arduino's GitHub, SHA-256 check, unpack, Start menu shortcut, then for the Leonardo
    /// the AVR boards and the two libraries the sketches need. It opens by itself when the sketch builder or the RP2350
    /// setup needs the tools.
    /// </summary>
    public partial class MainWindow
    {
        private StepOverlay? _arduinoUi;
        private StepOverlay Ard => _arduinoUi ??= new StepOverlay(this, () => (Panel)Content);
        private bool _arduinoSetupRunning;
        private CancellationTokenSource? _arduinoCts;
        private ArduinoIdeSetup.IdeRelease? _ideRelease;   // the latest Arduino IDE, once GitHub has said which
        private bool _ideOfferShowing;   // the offer is on screen (it shows the version once GitHub answers)

        private static readonly (string Key, string Label)[] LeonardoParts =
        {
            ("boards", "Arduino AVR boards"),
            ("uhs", "USB Host Shield Library 2.0"),
            ("hidp", "HID-Project"),
        };

        /// <summary>
        /// Offers to set up the Arduino IDE. <paramref name="leonardo"/>: also install the AVR boards and the libraries
        /// the Leonardo sketches need. <paramref name="then"/>: what to carry on with once it's set up.
        /// </summary>
        internal void OfferArduinoTools(bool leonardo, Action? then)
        {
            if (_arduinoSetupRunning)
            {
                Ard.Show();
                return;
            }

            Ard.Show();
            Ard.SetOverall(0);
            Ard.SetBadge("IDE", BadgeMode.Info);
            Ard.Title = "Set up the Arduino IDE";
            Ard.SetExtra(null);
            Ard.ClearRows();
            AddArduinoRows(leonardo);
            ShowIdeOffer(leonardo, _ideRelease);
            _ideOfferShowing = true;
            Ard.SetBar(null);
            Ard.SetNote($"The Arduino IDE goes in {ShortDir(ArduinoIdeSetup.InstallDir)}, where Arduino's own installer puts it, with a shortcut in the " +
                        "Start menu. Boards and libraries go where the IDE keeps them. To remove it later, delete that folder and the shortcut.", null);
            Ard.Footer = "";
            Ard.SetButtons(
                ("Set up now", true, () => _ = RunArduinoToolsSetupAsync(leonardo, then)),
                ("Not now", false, CloseArduinoOverlay));

            // Which version is the latest, and how big it is (the offer shows it once GitHub answers)
            if (_ideRelease == null)
                _ = Task.Run(() => ArduinoIdeSetup.LatestAsync(CancellationToken.None)).ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully) _ideRelease = t.Result;
                    if (_ideOfferShowing && !_arduinoSetupRunning && _ideRelease != null) ShowIdeOffer(leonardo, _ideRelease);
                }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void ShowIdeOffer(bool leonardo, ArduinoIdeSetup.IdeRelease? release)
        {
            string which = release == null ? "the latest Arduino IDE" : $"the Arduino IDE {release.Version} (the latest)";
            // Unpacked, the IDE takes about 2.7 times its zip (2.3.11: 198 MB zip, 531 MB on disk)
            string size = release == null ? "" : $" ({UpdateManager.FormatSize(release.Zip.Size)}, about {UpdateManager.FormatSize((long)(release.Zip.Size * 2.7))} on disk)";
            Ard.Text = "Whales needs Arduino's software to compile and upload sketches, and none is on this PC. It can set up the full Arduino IDE " +
                       $"for you: it downloads {which} from Arduino's GitHub{size}, checks it against GitHub's SHA-256 checksum and unpacks it. " +
                       "You get the Arduino IDE itself too, for your own sketches." +
                       (leonardo ? " Then it adds the Arduino AVR boards and the two libraries the sketches need (about 75 MB more to download, 400 MB on disk)." : "") +
                       " No installer and no admin rights.";
            Ard.SetRow("download", RowState.Waiting, release == null ? "" : UpdateManager.FormatSize(release.Zip.Size));
            Ard.SetRow("latest", RowState.Waiting, release == null ? "" : release.Version);
        }

        private void AddArduinoRows(bool leonardo)
        {
            Ard.AddRow("latest", "Find the latest version", _ideRelease?.Version ?? "", RowState.Waiting);
            Ard.AddRow("download", "Download the Arduino IDE", _ideRelease == null ? "" : UpdateManager.FormatSize(_ideRelease.Zip.Size), RowState.Waiting);
            Ard.AddRow("verify", "Check the download", "", RowState.Waiting);
            Ard.AddRow("unpack", "Unpack", "", RowState.Waiting);
            Ard.AddRow("shortcut", "Start menu shortcut", "", RowState.Waiting);
            if (leonardo)
                foreach (var (key, label) in LeonardoParts) Ard.AddRow(key, label, "", RowState.Waiting);
        }

        private void CloseArduinoOverlay()
        {
            if (_arduinoSetupRunning) return;
            _ideOfferShowing = false;
            Ard.Close();
        }

        private async Task RunArduinoToolsSetupAsync(bool leonardo, Action? then)
        {
            if (_arduinoSetupRunning) return;
            _arduinoSetupRunning = true;
            _ideOfferShowing = false;
            _arduinoCts = new CancellationTokenSource();
            var token = _arduinoCts.Token;

            Ard.Show();
            Ard.SetOverall(0);
            Ard.SetBadge("0%", BadgeMode.Progress);
            Ard.SetOverall(0);
            Ard.Title = "Setting up the Arduino IDE";
            Ard.Text = "Getting the Arduino IDE from Arduino's GitHub" + (leonardo ? ", then the AVR boards and the libraries" : "") +
                       ". This takes a few minutes on a normal connection.";
            Ard.ClearRows();
            AddArduinoRows(leonardo);
            Ard.SetNote("", null);
            Ard.Footer = "Asking GitHub for the latest version…";
            Ard.SetButtons(("Cancel", false, () => _arduinoCts?.Cancel()));

            // Of the ring: the download most, unpacking next, then the boards and libraries
            double downloadShare = leonardo ? 0.45 : 0.7, unpackShare = leonardo ? 0.2 : 0.25;
            string row = "latest";
            bool installedIde = false;
            try
            {
                if (!ArduinoUploader.IsAvailable)   // an Arduino IDE installed meanwhile counts too
                {
                    Ard.SetRow("latest", RowState.Active, "Asking GitHub…");
                    var release = _ideRelease = await ArduinoIdeSetup.LatestAsync(token);
                    // The very fallback object (a record: GitHub's answer for the same version would be equal to it by value)
                    Ard.SetRow("latest", RowState.Done, ReferenceEquals(release, ArduinoIdeSetup.Fallback) ? $"{release.Version} (GitHub didn't answer)" : release.Version);
                    string size = UpdateManager.FormatSize(release.Zip.Size);

                    var progress = new Progress<DownloadProgress>(p =>
                    {
                        if (!_arduinoSetupRunning) return;
                        double fraction = p.Total > 0 ? Math.Clamp((double)p.Done / p.Total, 0, 1) : 0;
                        Ard.SetOverall(0.02 + fraction * downloadShare);
                        Ard.SetRow("download", RowState.Active, $"{Math.Floor(fraction * 100)}%");
                        Ard.Footer = p.BytesPerSecond > 0
                            ? $"{UpdateManager.FormatSize(p.Done)} of {UpdateManager.FormatSize(p.Total)} · {UpdateManager.FormatSize((long)p.BytesPerSecond)}/s · {TimeLeft((p.Total - p.Done) / p.BytesPerSecond)}"
                            : $"{UpdateManager.FormatSize(p.Done)} of {UpdateManager.FormatSize(p.Total)}";
                    });
                    var unpacked = new Progress<double>(fraction =>
                    {
                        if (!_arduinoSetupRunning) return;
                        Ard.SetOverall(0.02 + downloadShare + fraction * unpackShare);
                        Ard.SetRow("unpack", RowState.Active, $"{Math.Floor(fraction * 100)}%");
                    });
                    await ArduinoIdeSetup.InstallAsync(release, progress, step =>
                    {
                        if (row != "latest")
                            Ard.SetRow(row, RowState.Done, row switch { "download" => size, "verify" => "SHA-256 matches", _ => "Done" });
                        row = step;
                        Ard.SetRow(step, RowState.Active, step switch { "download" => "Connecting…", "verify" => "SHA-256…", "unpack" => "Unpacking…", _ => "Adding…" });
                        Ard.Footer = step switch { "verify" => "Checking the download", "unpack" => "Unpacking the Arduino IDE", "shortcut" => "", _ => "Connecting…" };
                    }, unpacked, token);
                    installedIde = true;
                    Ard.SetRow("shortcut", RowState.Done, ArduinoIdeSetup.HasShortcut ? "Added" : "Skipped");
                    Ard.Footer = "";
                }
                else
                {
                    foreach (var key in new[] { "latest", "download", "verify", "unpack", "shortcut" }) Ard.SetRow(key, RowState.Done, "Already there");
                }
                double toolShare = 0.02 + downloadShare + unpackShare;
                Ard.SetOverall(toolShare + 0.05);

                if (leonardo)
                {
                    // AVR boards and libraries: the progress lines say which one is being installed
                    row = "boards";
                    Ard.SetRow("boards", RowState.Active, "Checking…");
                    var installing = new HashSet<string>();
                    using var slow = CancellationTokenSource.CreateLinkedTokenSource(token);
                    _ = ShowSlowToolsNoteAsync(slow.Token);
                    var outcome = await ArduinoUploader.PrepareForWhalesSketchesAsync(line =>
                    {
                        string? key = line.Contains("AVR boards") ? "boards" : line.Contains("USB Host Shield") ? "uhs" : line.Contains("HID-Project") ? "hidp" : null;
                        if (key == null) return;
                        foreach (var (earlier, _) in LeonardoParts.TakeWhile(p => p.Key != key))
                            if (Ard.RowStatus(earlier) is "Checking…" or "Installing…")
                                Ard.SetRow(earlier, RowState.Done, installing.Contains(earlier) ? "Installed" : "Already there");
                        row = key;
                        installing.Add(key);
                        Ard.SetRow(key, RowState.Active, "Installing…");
                        Ard.SetOverall(toolShare + (1 - toolShare) * (key switch { "boards" => 0.1, "uhs" => 0.6, _ => 0.8 }));
                        Ard.Footer = line;
                    }, token);
                    slow.Cancel();
                    Ard.SetNote("", null);
                    if (outcome.Cancelled) throw new OperationCanceledException();
                    if (!outcome.Success) throw new InvalidOperationException(outcome.Output);
                    foreach (var (key, _) in LeonardoParts)
                        if (Ard.RowStatus(key) is not "Installed" and not "Already there")
                            Ard.SetRow(key, RowState.Done, installing.Contains(key) ? "Installed" : "Already there");
                }

                Ard.SetOverall(1);
                Ard.SetBadge("✓", BadgeMode.Done);
                Ard.Title = "The Arduino IDE is ready";
                Ard.Text = "Whales can compile and upload sketches now" + (then != null ? ". Carry on where you were." : ".") +
                           (installedIde && ArduinoIdeSetup.HasShortcut ? " The Arduino IDE is in the Start menu too, for your own sketches." : "");
                Ard.Footer = "";
                var buttons = new List<(string, bool, Action)>();
                if (then != null) buttons.Add(("Carry on", true, () => { Ard.Close(); then(); }));
                if (installedIde && File.Exists(ArduinoIdeSetup.IdeExe))
                    buttons.Add(("Open the Arduino IDE", false, () => OpenUrl(ArduinoIdeSetup.IdeExe)));
                buttons.Add(("Close", then == null, CloseArduinoOverlay));
                Ard.SetButtons(buttons.ToArray());
            }
            catch (OperationCanceledException)
            {
                Ard.SetRow(row, RowState.Failed, "Cancelled");
                ShowArduinoError("Setup cancelled", "Whatever finished is kept: set it up again any time and it carries on from there.",
                    () => _ = RunArduinoToolsSetupAsync(leonardo, then));
            }
            catch (Exception ex)
            {
                Ard.SetRow(row, RowState.Failed, "Failed");
                LogManager.Log(LogManager.LogLevel.Error, $"Arduino tools setup failed: {ex}");
                ShowArduinoError("The Arduino IDE isn't set up", ex.Message, () => _ = RunArduinoToolsSetupAsync(leonardo, then));
            }
            finally
            {
                _arduinoSetupRunning = false;
                _arduinoCts?.Dispose();
                _arduinoCts = null;
                RefreshArduinoToolsText();   // also after a cancel or failure: the IDE may already be unpacked
            }
        }

        /// <summary>When the boards and libraries take a while (the first start of freshly unpacked tools can, while Windows
        /// checks them), says so instead of looking stuck.</summary>
        private async Task ShowSlowToolsNoteAsync(CancellationToken token)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(25), token); }
            catch (OperationCanceledException) { return; }
            if (_arduinoSetupRunning)
                Ard.SetNote("Still working. The first start of Arduino's tools can take a few minutes while Windows checks the new files.", null);
        }

        private void ShowArduinoError(string title, string text, Action retry)
        {
            Ard.SetBadge("!", BadgeMode.Warning);
            Ard.Title = title;
            Ard.Text = text;
            Ard.SetBar(null);
            Ard.Footer = "";
            Ard.SetButtons(("Try again", true, retry), ("Arduino's website", false, () => OpenUrl("https://www.arduino.cc/en/software")),
                           ("Close", false, CloseArduinoOverlay));
        }

        /// <summary>The sketch builder's and the RP2350 page's lines about the Arduino tools, after a setup.</summary>
        private void RefreshArduinoToolsText()
        {
            RefreshSketchToolsText();
            RefreshRp2350Tools();
        }
    }
}
