using Other;
using Whales2.AILogic;
using Whales2.Class;
using Whales2.Other;
using Whales2.UILibrary;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BadgeMode = Whales2.UILibrary.StepOverlay.BadgeMode;

namespace Whales2
{
    /// <summary>
    /// "Report a bug" (Settings and About): shows the report first, then opens a new GitHub issue with the versions
    /// and PC details filled in (Other/BugReport.cs). Nothing is sent from Whales; the user submits it on GitHub.
    /// </summary>
    public partial class MainWindow
    {
        private StepOverlay? _bugUi;
        private StepOverlay BugUi => _bugUi ??= new StepOverlay(this, () => (Panel)Content);
        /// <summary>The details being gathered: a card opened again meanwhile waits for the same ones.</summary>
        private Task<string>? _bugCollect;

        internal void OpenBugReport() => _ = OpenBugReportAsync();

        private async Task OpenBugReportAsync()
        {
            var ui = BugUi;
            if (_bugCollect is { IsCompleted: false } && ui.IsOpen)
            {
                ui.Show();
                return;
            }
            // A card closed while gathering is built again here, and filled by whichever card is open when it's done
            ui.Show();
            int generation = ui.Generation;
            ui.SetOverall(0);
            ui.SetBadge("", BadgeMode.Progress);
            ui.Title = "Report a bug";
            ui.Text = "Gathering your Whales version and PC details…";
            ui.ClearRows();
            ui.SetExtra(null);
            ui.SetNote("", null);
            ui.SetBar(null);
            ui.Footer = "";
            ui.SetButtons(("Cancel", false, CloseBugReport));

            try
            {
                var collect = _bugCollect is { IsCompleted: false } running ? running : _bugCollect = CollectBugReportAsync();
                string body = await collect;
                if (!ui.IsOpen || ui.Generation != generation) return;   // closed meanwhile
                ShowBugPreview(body);
            }
            catch (Exception ex)
            {
                if (!ui.IsOpen || ui.Generation != generation) return;
                ui.SetBadge("!", BadgeMode.Warning);
                ui.Text = $"Whales couldn't gather the details ({ex.Message}). You can still open a new issue and describe the problem.";
                ui.SetButtons(("Open GitHub", true, () => { OpenUrl(BugReport.NewIssueUrl(BugReport.Title, "")); CloseBugReport(); }),
                              ("Cancel", false, CloseBugReport));
            }
        }

        private async Task<string> CollectBugReportAsync()
        {
            try
            {
                var snapshot = BugSnapshot();
                return await Task.Run(() => BugReport.BuildBody(BugReport.Collect(snapshot), BugReport.ForThisPc()));
            }
            catch (Exception ex)
            {
                LogManager.Log(LogManager.LogLevel.Warning, $"Couldn't put the bug report together: {ex.Message}");
                throw;
            }
        }

        /// <summary>What only the app knows, read here on the UI thread.</summary>
        private BugReportSnapshot BugSnapshot()
        {
            var ai = FileManager.AIManager;
            bool running = ai?.IsRunning == true;
            string? Dropdown(string key) => Dictionary.dropdownState.TryGetValue(key, out var value) ? value?.ToString() : null;
            double dpi = 1;
            try { dpi = VisualTreeHelper.GetDpi(this).DpiScaleX; } catch { }

            return new BugReportSnapshot(
                Engine: _cudaSetupRunning ? "CUDA setup running"
                    : running ? AIManager.ExecutionProvider
                    : AIManager.ExecutionProvider is { Length: > 0 } provider && provider != "N/A" ? $"{provider} (model not running)" : "no model running",
                DirectMLAdapter: AIManager.DirectMLAdapterName,
                CudaError: AIManager.LastCudaError,
                Device: _pagesBuilt ? SelectedMovementMethod : Dropdown("Mouse Movement Method") ?? "unknown",
                DeviceConnected: _pagesBuilt && DeviceConnected,
                CaptureMethod: Dropdown("Screen Capture Method"),
                ImageSize: Dropdown("Image Size"),
                ModelFile: Dictionary.lastLoadedModel,
                ModelRunning: running,
                DisplayWidth: DisplayManager.ScreenWidth,
                DisplayHeight: DisplayManager.ScreenHeight,
                DisplayNumber: DisplayManager.CurrentDisplayIndex + 1,
                DisplayCount: DisplayManager.DisplayCount,
                DpiScale: dpi,
                LastError: LogManager.LastError?.Message);
        }

        private void ShowBugPreview(string body)
        {
            var ui = BugUi;
            var link = BugReport.Link(BugReport.Title, body);

            ui.SetBadge("BUG", BadgeMode.Info);
            ui.Title = "Report a bug";
            ui.Text = "This opens a new issue on GitHub with the details below filled in, so you only describe what happened. " +
                      "Nothing is sent until you submit it there. Your folders, user name and PC name are left out.";
            ui.SetExtra(new TextBox
            {
                Text = body, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 260, Padding = new Thickness(8),
                VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = Res<FontFamily>("UIMonoFont"), FontSize = 11.5,
                Background = Res<Brush>("UI.KeyBg"), Foreground = Res<Brush>("UI.TextSoft"), BorderBrush = Res<Brush>("UI.Box")
            });
            ui.SetNote(link.BodyOnClipboard
                ? "These details are too long to fit in a link: Open GitHub copies them, then you paste them into the issue (Ctrl+V)."
                : "You need a GitHub account to submit it.", null);
            ui.Footer = "";
            ui.SetButtons(("Open GitHub", true, () => OpenBugIssue(body, link)),
                          ("Copy", false, () => ui.SetNote(CopyText(body) ? "Copied. Paste it into a new issue on GitHub." : "Couldn't use the clipboard: another program has it open. Try again.", null)),
                          ("Cancel", false, CloseBugReport));
        }

        private void OpenBugIssue(string body, BugReportLink link)
        {
            if (link.BodyOnClipboard && !CopyText(body))
            {
                BugUi.SetNote("Couldn't copy the details: another program has the clipboard open. Try again, or use Copy.", StepOverlay.Amber);
                return;
            }
            OpenUrl(link.Url);
            CloseBugReport();
        }

        private static bool CopyText(string text)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Clipboard.SetText(text);
                    return true;
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                    Thread.Sleep(60);   // another program has the clipboard open for a moment
                }
            }
            return false;
        }

        private void CloseBugReport() => _bugUi?.Close();
    }
}
