using Other;
using Whales2.MouseMovementLibraries.SketchBuilder;
using Whales2.UILibrary;
using System.Windows;
using System.Windows.Controls;
using RowState = Whales2.UILibrary.StepOverlay.RowState;
using BadgeMode = Whales2.UILibrary.StepOverlay.BadgeMode;

namespace Whales2
{
    /// <summary>
    /// The animated window (the same card as the CUDA setup) that sets up Arduino's command-line tool when no Arduino
    /// software is on the PC: download, SHA-256 check, unpack, then for the Leonardo the AVR boards and the two
    /// libraries the sketches need. It opens by itself when the sketch builder or the RP2350 setup needs the tools.
    /// </summary>
    public partial class MainWindow
    {
        private StepOverlay? _arduinoUi;
        private StepOverlay Ard => _arduinoUi ??= new StepOverlay(this, () => (Panel)Content);
        private bool _arduinoSetupRunning;
        private CancellationTokenSource? _arduinoCts;

        private static readonly (string Key, string Label)[] LeonardoParts =
        {
            ("boards", "Arduino AVR boards"),
            ("uhs", "USB Host Shield Library 2.0"),
            ("hidp", "HID-Project"),
        };

        /// <summary>
        /// Offers to set up arduino-cli. <paramref name="leonardo"/>: also install the AVR boards and the libraries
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
            Ard.SetBadge("CLI", BadgeMode.Info);
            Ard.Title = "Set up the Arduino tools";
            Ard.Text = "Whales needs Arduino's tools to compile and upload sketches, and none are on this PC. It can set up Arduino's own " +
                       $"command-line tool for you (arduino-cli {ArduinoCliSetup.Version}, the tool inside the Arduino IDE 2): it downloads it from " +
                       $"Arduino's GitHub ({UpdateManager.FormatSize(ArduinoCliSetup.DownloadSize)}), checks it against Arduino's SHA-256 checksum and unpacks it." +
                       (leonardo ? " Then it adds the Arduino AVR boards and the two libraries the sketches need (about 75 MB to download, 330 MB on disk)." : "") +
                       " Nothing is installed in Windows and no admin rights are needed.";
            Ard.SetExtra(null);
            Ard.ClearRows();
            AddArduinoRows(leonardo);
            Ard.SetBar(null);
            Ard.SetNote($"arduino-cli goes in {ShortDir(ArduinoCliSetup.InstallDir)}. Boards and libraries go where the Arduino IDE keeps them, " +
                        "so an Arduino IDE you install later uses them too. Prefer the full Arduino IDE? Install it yourself and Whales uses it instead.", null);
            Ard.Footer = "";
            Ard.SetButtons(
                ("Set up now", true, () => _ = RunArduinoToolsSetupAsync(leonardo, then)),
                ("Get the Arduino IDE", false, () => OpenUrl("https://www.arduino.cc/en/software")),
                ("Not now", false, CloseArduinoOverlay));
        }

        private void AddArduinoRows(bool leonardo)
        {
            Ard.AddRow("download", "Download arduino-cli", UpdateManager.FormatSize(ArduinoCliSetup.DownloadSize), RowState.Waiting);
            Ard.AddRow("verify", "Check the download", "", RowState.Waiting);
            Ard.AddRow("unpack", "Unpack", "", RowState.Waiting);
            if (leonardo)
                foreach (var (key, label) in LeonardoParts) Ard.AddRow(key, label, "", RowState.Waiting);
        }

        private void CloseArduinoOverlay()
        {
            if (_arduinoSetupRunning) return;
            Ard.Close();
        }

        private async Task RunArduinoToolsSetupAsync(bool leonardo, Action? then)
        {
            if (_arduinoSetupRunning) return;
            _arduinoSetupRunning = true;
            _arduinoCts = new CancellationTokenSource();
            var token = _arduinoCts.Token;

            Ard.Show();
            Ard.SetOverall(0);
            Ard.SetBadge("0%", BadgeMode.Progress);
            Ard.SetOverall(0);
            Ard.Title = "Setting up the Arduino tools";
            Ard.Text = "Getting Arduino's command-line tool" + (leonardo ? ", then the AVR boards and the libraries" : "") +
                       ". This takes a minute or two on a normal connection.";
            Ard.ClearRows();
            AddArduinoRows(leonardo);
            Ard.SetNote("", null);
            Ard.Footer = "Connecting…";
            Ard.SetButtons(("Cancel", false, () => _arduinoCts?.Cancel()));

            double toolShare = leonardo ? 0.35 : 0.95;   // of the ring, for the download
            string row = "download";
            try
            {
                if (!ArduinoUploader.IsAvailable)   // an Arduino IDE installed meanwhile counts too
                {
                    var progress = new Progress<DownloadProgress>(p =>
                    {
                        if (!_arduinoSetupRunning) return;
                        double fraction = p.Total > 0 ? Math.Clamp((double)p.Done / p.Total, 0, 1) : 0;
                        Ard.SetOverall(fraction * toolShare);
                        Ard.SetRow("download", RowState.Active, $"{Math.Floor(fraction * 100)}%");
                        Ard.Footer = p.BytesPerSecond > 0
                            ? $"{UpdateManager.FormatSize(p.Done)} of {UpdateManager.FormatSize(p.Total)} · {UpdateManager.FormatSize((long)p.BytesPerSecond)}/s · {TimeLeft((p.Total - p.Done) / p.BytesPerSecond)}"
                            : $"{UpdateManager.FormatSize(p.Done)} of {UpdateManager.FormatSize(p.Total)}";
                    });
                    await ArduinoCliSetup.InstallAsync(progress, step =>
                    {
                        if (step != "download") Ard.SetRow(row, RowState.Done, row == "download" ? UpdateManager.FormatSize(ArduinoCliSetup.DownloadSize) : "Done");
                        row = step;
                        Ard.SetRow(step, RowState.Active, step switch { "download" => "Connecting…", "verify" => "SHA-256…", _ => "Unpacking…" });
                        if (step != "download") Ard.Footer = "";
                    }, token);
                    Ard.SetRow("verify", RowState.Done, "SHA-256 matches");
                    Ard.SetRow("unpack", RowState.Done, "Done");
                }
                else
                {
                    foreach (var key in new[] { "download", "verify", "unpack" }) Ard.SetRow(key, RowState.Done, "Already there");
                }
                Ard.SetOverall(toolShare + 0.05);

                if (leonardo)
                {
                    // AVR boards and libraries: the progress lines say which one is being installed
                    row = "boards";
                    Ard.SetRow("boards", RowState.Active, "Checking…");
                    var installing = new HashSet<string>();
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
                        Ard.SetOverall(key switch { "boards" => 0.5, "uhs" => 0.8, _ => 0.9 });
                        Ard.Footer = line;
                    }, token);
                    if (outcome.Cancelled) throw new OperationCanceledException();
                    if (!outcome.Success) throw new InvalidOperationException(outcome.Output);
                    foreach (var (key, _) in LeonardoParts)
                        if (Ard.RowStatus(key) is not "Installed" and not "Already there")
                            Ard.SetRow(key, RowState.Done, installing.Contains(key) ? "Installed" : "Already there");
                }

                Ard.SetOverall(1);
                Ard.SetBadge("✓", BadgeMode.Done);
                Ard.Title = "The Arduino tools are ready";
                Ard.Text = "Whales can compile and upload sketches now" + (then != null ? ". Carry on where you were." : ".");
                Ard.Footer = "";
                if (then != null)
                    Ard.SetButtons(("Carry on", true, () => { Ard.Close(); then(); }), ("Close", false, CloseArduinoOverlay));
                else
                    Ard.SetButtons(("Close", true, CloseArduinoOverlay));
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
                ShowArduinoError("The Arduino tools aren't set up", ex.Message, () => _ = RunArduinoToolsSetupAsync(leonardo, then));
            }
            finally
            {
                _arduinoSetupRunning = false;
                _arduinoCts?.Dispose();
                _arduinoCts = null;
                RefreshArduinoToolsText();   // also after a cancel or failure: arduino-cli may already be unpacked
            }
        }

        private void ShowArduinoError(string title, string text, Action retry)
        {
            Ard.SetBadge("!", BadgeMode.Warning);
            Ard.Title = title;
            Ard.Text = text;
            Ard.SetBar(null);
            Ard.Footer = "";
            Ard.SetButtons(("Try again", true, retry), ("Get the Arduino IDE", false, () => OpenUrl("https://www.arduino.cc/en/software")),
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
