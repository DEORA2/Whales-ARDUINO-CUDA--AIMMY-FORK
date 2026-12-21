using Whales2.AILogic;
using Whales2.Other;
using Whales2.UILibrary;
using Other;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using Visuality;
using IOPath = System.IO.Path;
using RowState = Whales2.UILibrary.StepOverlay.RowState;
using TrtBadge = Whales2.UILibrary.StepOverlay.BadgeMode;

namespace Whales2
{
    /// <summary>
    /// TensorRT setup (CUDA build). Whales downloads NVIDIA's TensorRT runtime for the cards on this PC from its own
    /// GitHub release, checks every file against the sizes and SHA-256s built into it and puts the DLLs in its own
    /// folder. A TensorRT folder the user downloaded from NVIDIA can be used instead: the DLLs ONNX Runtime needs are
    /// checked and copied from it.
    /// </summary>
    public partial class MainWindow
    {
        private StepOverlay? _trtUi;
        private StepOverlay Trt => _trtUi ??= new StepOverlay(this, () => (Panel)Content);
        private bool _trtCopying;
        private CancellationTokenSource? _trtCts;

        /// <summary>Performance → Set up TensorRT, the Engine dropdown, and the button on the "CUDA is set up" screen.</summary>
        internal void OpenTensorRtSetup()
        {
            if (AppInfo.IsDirectML)
            {
                new NoticeBar("TensorRT is for the CUDA build (NVIDIA cards).", 4000).Show();
                return;
            }
            if (Trt.IsOpen)
            {
                Trt.Show();
                return;
            }

            var cuda = CudaSetup.Check();
            if (cuda.State == CudaState.NoNvidiaGpu) { RenderTrtNoGpu(); return; }
            // No card here that the CUDA build runs on: TensorRT (on top of CUDA) can't help, the DirectML build can
            if (CudaDevices.List().Count > 0 && CudaDevices.FirstSupported() == null && TooOldCardMessage() is { } tooOld)
            {
                RenderCudaGpuTooOld(tooOld);
                return;
            }
            if (cuda.State is not (CudaState.Ready or CudaState.NotOnPath)) { RenderTrtNeedsCuda(); return; }

            var check = TensorRtSetup.Check();
            var plan = TrtCardPlan();
            if (check.Ready) RenderTrtReady(check, plan);
            else RenderTrtOffer(check, plan);
        }

        /// <summary>
        /// What this PC's NVIDIA cards need from Whales' TensorRT download (every card's builder resource). Cards the CUDA
        /// build can't run on (CudaDevices.RunsCudaBuild) need nothing: TensorRT never runs on them either.
        /// </summary>
        private static TensorRtCardPlan TrtCardPlan() =>
            TensorRtSetup.Package.PlanFor(CudaDevices.List()
                .Where(d => d.Compute is not { } c || CudaDevices.RunsCudaBuild(c))
                .Select(d => (d.Name, d.Compute)));

        #region Screens

        private void RenderTrtOffer(TensorRtCheck check, TensorRtCardPlan plan)
        {
            bool foundBroken = check.Problem != null && check.Problem != TensorRtSetup.NotSetUp;
            string brokenNote = foundBroken ? $"Found TensorRT that can't be used: {check.Problem}" : "";
            if (plan.Files.Count == 0)
            {
                if (plan.Cards.Count > 0 && plan.Cards.All(c => c.Compute != null)) RenderTrtUnsupported(plan);
                else RenderTrtManual(brokenNote, "Whales couldn't tell which kind of NVIDIA card this is, so it can't pick TensorRT's files for it. " +
                                                 "You can still set up TensorRT from NVIDIA's download.");
                return;
            }

            var package = TensorRtSetup.Package;
            var missing = TensorRtDownloader.Missing(plan.Files);
            long download = missing.Sum(f => f.AssetSize);
            long need = TensorRtDownloader.SpaceNeeded(missing), free = TensorRtSetup.FreeSpace();
            string drive = IOPath.GetPathRoot(TensorRtSetup.InstallRoot)?.TrimEnd('\\') ?? "C:";

            Trt.Show();
            Trt.SetBadge("TRT", TrtBadge.Info);
            Trt.Title = "Set up TensorRT";
            Trt.Text = "TensorRT optimizes the model for your NVIDIA card and often runs it faster than CUDA.\n\n" +
                       $"Whales downloads NVIDIA's TensorRT {package.ShortVersion} runtime for {SupportedCardsText(plan)} " +
                       (download > 0 ? $"(about {CudaSetup.Mb(download)}) from Whales' GitHub, " : "from Whales' GitHub (its files are already here), ") +
                       "checks every file against the checksums built into Whales and puts it in Whales' own folder. Nothing else on your PC changes.";
            Trt.SetExtra(TrtLicenceLine());
            Trt.ClearRows();
            AddTrtDownloadRows(download);
            var notes = new List<string>();
            if (foundBroken) notes.Add(brokenNote);
            if (OtherCardsText(plan) is string others) notes.Add(others);
            notes.Add($"It goes in {ShortDir(TensorRtSetup.InstallBin)} and takes about {CudaSetup.Mb(plan.DiskBytes)} there." +
                      (need > 0 ? $" Setting it up needs about {CudaSetup.Mb(need)} free on {drive} ({CudaSetup.Mb(free)} free)." : ""));
            Trt.SetNote(string.Join("\n\n", notes), foundBroken || free < need ? StepOverlay.Amber : null);
            Trt.SetBar(null);
            Trt.Footer = "";
            Trt.SetButtons(
                ("Set up TensorRT", true, () => _ = RunTensorRtDownloadAsync(plan)),
                ("Use a folder I downloaded", false, ChooseTensorRtFolder),
                ("Close", false, CloseTrtOverlay));
        }

        /// <summary>Setting up from NVIDIA's download, when Whales can't pick the files for this PC's card.</summary>
        private void RenderTrtManual(string note, string why)
        {
            Trt.Show();
            Trt.SetBadge("TRT", TrtBadge.Info);
            Trt.Title = "Set up TensorRT";
            Trt.Text = "TensorRT optimizes the model for your NVIDIA card and often runs it faster than CUDA. " + why + " Three steps:";
            Trt.SetExtra(TrtLicenceLine());
            Trt.ClearRows();
            Trt.AddRow("download", "Download TensorRT 10 for Windows and CUDA 13", "the zip for CUDA 13.x", RowState.Waiting);
            Trt.AddRow("unzip", "Unzip it anywhere", "", RowState.Waiting);
            Trt.AddRow("pick", "Choose the unzipped folder here", "", RowState.Waiting);
            Trt.SetNote(
                (note.Length > 0 ? note + "\n\n" : "") +
                $"Whales checks the files and copies the ones it needs to {ShortDir(TensorRtSetup.InstallBin)} (they're large); " +
                "the folder you pick isn't changed.",
                note.Length > 0 ? StepOverlay.Amber : null);
            Trt.SetBar(null);
            Trt.Footer = "";
            Trt.SetButtons(
                ("Open NVIDIA's page", false, () => OpenUrl(TensorRtSetup.DownloadPage)),
                ("Choose the unzipped folder", true, ChooseTensorRtFolder),
                ("Close", false, CloseTrtOverlay));
        }

        private void RenderTrtUnsupported(TensorRtCardPlan plan)
        {
            Trt.Show();
            Trt.SetBadge("!", TrtBadge.Warning);
            Trt.Title = "TensorRT doesn't support this card";
            string cards = string.Join(" and ", plan.Cards.Select(c => $"{c.Name} (compute capability {c.Compute})"));
            Trt.Text = $"TensorRT 10 doesn't support your {cards}. It needs an NVIDIA card with compute capability 7.5 or newer " +
                       "(the GTX 16 and RTX 20 series and newer).";
            Trt.SetExtra(null);
            Trt.ClearRows();
            Trt.SetNote("", null);
            Trt.SetBar(null);
            Trt.Footer = "";
            Trt.SetButtons(("Close", true, CloseTrtOverlay));
        }

        private void RenderTrtReady(TensorRtCheck check, TensorRtCardPlan plan)
        {
            Trt.Show();
            Trt.SetBadge("✓", TrtBadge.Done);
            Trt.Title = "TensorRT is set up";
            bool inUse = EngineSettings.UseTensorRt;
            Trt.Text = $"TensorRT {check.VersionText} is ready" + (check.OwnCopy ? " in Whales' own folder." : ", found on your PATH.") +
                       (inUse ? " It's the chosen engine." : " Pick it as the Engine on the Performance page, or switch to it here.") +
                       "\n\nThe first time a model loads with TensorRT it's optimized for your card, which takes a few minutes. After that it loads quickly.";
            Trt.SetExtra(null);
            Trt.ClearRows();
            Trt.AddRow("found", $"TensorRT {check.VersionText}", ShortDir(check.Folder ?? ""), RowState.Done);

            // A card added since (or a card switch): Whales' download has no builder resource for it yet
            var missing = check.OwnCopy && check.FromPackage ? TensorRtDownloader.Missing(plan.Files) : new List<TensorRtPackageFile>();
            var cardsWithout = plan.Cards.Where(c => c.Arch != null && missing.Any(f => f.Arch == c.Arch)).Select(c => c.Name).Distinct().ToList();
            if (missing.Count > 0)
            {
                Trt.SetNote($"Whales' copy has no TensorRT file for your {string.Join(" and ", cardsWithout.DefaultIfEmpty("card"))} yet " +
                            $"(about {CudaSetup.Mb(missing.Sum(f => f.AssetSize))} to download). Without it TensorRT can't optimize models on that card.",
                            StepOverlay.Amber);
            }
            else
            {
                Trt.SetNote("", null);
            }
            Trt.SetBar(null);
            Trt.Footer = "";
            var buttons = new List<(string, bool, Action)>();
            if (!inUse) buttons.Add(("Use TensorRT now", true, () => { CloseTrtOverlay(); _ = UseTensorRtAsync(); }));
            if (missing.Count > 0) buttons.Add((missing.Count == 1 ? "Download it" : "Download them", inUse, () => _ = RunTensorRtDownloadAsync(plan)));
            buttons.Add(("Use a folder I downloaded", false, ChooseTensorRtFolder));
            buttons.Add(("Close", inUse && missing.Count == 0, CloseTrtOverlay));
            Trt.SetButtons(buttons.ToArray());
        }

        private void RenderTrtNeedsCuda()
        {
            Trt.Show();
            Trt.SetBadge("!", TrtBadge.Warning);
            Trt.Title = "Set up CUDA first";
            Trt.Text = "TensorRT runs on top of CUDA 13 and cuDNN 9, and they aren't ready on this PC yet. Set them up first, then come back here.";
            Trt.SetExtra(null);
            Trt.ClearRows();
            Trt.SetNote("", null);
            Trt.SetBar(null);
            Trt.Footer = "";
            Trt.SetButtons(("Set up CUDA", true, () => { CloseTrtOverlay(); OpenCudaSetup(); }), ("Close", false, CloseTrtOverlay));
        }

        private void RenderTrtNoGpu()
        {
            Trt.Show();
            Trt.SetBadge("CPU", TrtBadge.Info);
            Trt.Title = "No NVIDIA GPU found";
            Trt.Text = "TensorRT needs an NVIDIA graphics card.";
            Trt.SetExtra(null);
            Trt.ClearRows();
            Trt.SetNote("", null);
            Trt.SetBar(null);
            Trt.Footer = "";
            Trt.SetButtons(("Close", true, CloseTrtOverlay));
        }

        /// <summary>"your NVIDIA GeForce RTX 4080 Laptop GPU", or "your 2 NVIDIA cards".</summary>
        private static string SupportedCardsText(TensorRtCardPlan plan)
        {
            var names = plan.Cards.Where(c => c.Arch != null).Select(c => c.Name).ToList();
            return names.Count == 1 ? $"your {names[0]}" : $"your {names.Count} NVIDIA cards";
        }

        /// <summary>Cards on this PC TensorRT won't run on, if any.</summary>
        private static string? OtherCardsText(TensorRtCardPlan plan)
        {
            var lines = new List<string>();
            foreach (var card in plan.Cards.Where(c => c.Arch == null))
            {
                lines.Add(card.Compute is { } compute
                    ? $"TensorRT 10 doesn't support the {card.Name} (compute capability {compute}), so it isn't used on that card."
                    : $"Whales couldn't tell which kind of card the {card.Name} is, so TensorRT may not work on it.");
            }
            return lines.Count > 0 ? string.Join(" ", lines) : null;
        }

        /// <summary>The line under the offer's text: TensorRT is NVIDIA's software, with a link to NVIDIA's licence for it.</summary>
        private TextBlock TrtLicenceLine()
        {
            var link = new Hyperlink(new Run("NVIDIA's TensorRT licence")) { TextDecorations = null, Cursor = Cursors.Hand, ToolTip = TensorRtPackage.LicenceUrl };
            link.SetResourceReference(TextElement.ForegroundProperty, "ThemeColor");
            link.MouseEnter += (_, _) => link.TextDecorations = TextDecorations.Underline;
            link.MouseLeave += (_, _) => link.TextDecorations = null;
            link.Click += (_, _) => OpenUrl(TensorRtPackage.LicenceUrl);
            var text = MakeSmall("TensorRT is NVIDIA's software, used under ", 12.5);
            text.Inlines.Add(link);
            text.Inlines.Add(new Run("."));
            text.TextWrapping = TextWrapping.Wrap;
            text.HorizontalAlignment = HorizontalAlignment.Center;
            text.Margin = new Thickness(0, 10, 0, 0);
            return text;
        }

        #endregion

        #region Automatic setup (Whales' GitHub)

        private void AddTrtDownloadRows(long download)
        {
            Trt.AddRow("download", "Download TensorRT", download > 0 ? CudaSetup.Mb(download) : "", RowState.Waiting);
            Trt.AddRow("check", "Check every file", "", RowState.Waiting);
            Trt.AddRow("unpack", "Unpack", "", RowState.Waiting);
            Trt.AddRow("test", "Load TensorRT", "", RowState.Waiting);
        }

        private async Task RunTensorRtDownloadAsync(TensorRtCardPlan plan)
        {
            if (_trtCopying) return;
            _trtCopying = true;
            _trtCts = new CancellationTokenSource();
            var token = _trtCts.Token;
            var package = TensorRtSetup.Package;

            Trt.Show();
            Trt.SetBadge("0%", TrtBadge.Progress);
            Trt.Title = "Setting up TensorRT";
            Trt.Text = $"Downloading NVIDIA's TensorRT {package.ShortVersion} runtime from Whales' GitHub and checking every file. " +
                       "You can keep using Whales: hide this and it carries on. The TensorRT row on the Performance page brings it back.";
            Trt.SetExtra(null);
            Trt.ClearRows();
            AddTrtDownloadRows(TensorRtDownloader.Missing(plan.Files).Sum(f => f.AssetSize));
            Trt.SetNote("", null);
            Trt.SetOverall(0);
            Trt.Footer = "Starting…";
            Trt.SetButtons(("Hide", false, Trt.Hide), ("Cancel", false, () => _trtCts?.Cancel()));

            string activeRow = "download";
            var progress = new Progress<TensorRtProgress>(p =>
            {
                activeRow = p.Step switch { TensorRtStep.Checking => "check", TensorRtStep.Unpacking => "unpack", TensorRtStep.Done => "test", _ => "download" };
                switch (p.Step)
                {
                    case TensorRtStep.Preparing:
                        Trt.SetRow("download", RowState.Active, "Looking at the files already there…");
                        Trt.Footer = "";
                        break;
                    case TensorRtStep.Downloading:
                        Trt.SetRow("download", RowState.Active, $"{CudaSetup.Mb(p.BytesDone)} of {CudaSetup.Mb(p.BytesTotal)}" +
                                                               (p.BytesPerSecond > 0 ? $" · {CudaSetup.Mb((long)p.BytesPerSecond)}/s" : ""));
                        Trt.Footer = p.BytesPerSecond > 0 ? $"{p.File} · {TimeLeft((p.BytesTotal - p.BytesDone) / p.BytesPerSecond)}" : p.File;
                        break;
                    case TensorRtStep.Checking:
                        Trt.Footer = $"Checking {p.File}";
                        break;
                    case TensorRtStep.Unpacking:
                        Trt.Footer = $"Unpacking {p.File}";
                        break;
                    case TensorRtStep.Done:
                        Trt.Footer = "";
                        break;
                }
                if (p.Step != TensorRtStep.Preparing)
                {
                    if (p.FileCount == 0) Trt.SetRow("download", RowState.Done, "Nothing missing");
                    else if (p.BytesDone >= p.BytesTotal && p.Step != TensorRtStep.Downloading) Trt.SetRow("download", RowState.Done, CudaSetup.Mb(p.BytesTotal));
                    SetTrtStepRow("check", p.Step == TensorRtStep.Checking, p.FilesChecked, p.FileCount, "Every file matches");
                    SetTrtStepRow("unpack", p.Step == TensorRtStep.Unpacking, p.FilesUnpacked, p.FileCount, p.FileCount == 0 ? "Nothing to unpack" : "In Whales' folder");
                }
                Trt.SetOverall(0.95 * p.Overall);
            });

            try
            {
                using (var downloader = new TensorRtDownloader(package))
                    await downloader.InstallAsync(plan.Files, progress, token);
                Trt.SetButtons(("Hide", false, Trt.Hide));
                activeRow = "test";
                await FinishTrtSetupAsync();
            }
            catch (OperationCanceledException)
            {
                Trt.SetRow(activeRow, RowState.Failed, "Cancelled");
                ShowTrtError("Setup cancelled",
                    "Nothing half-downloaded is kept or used. Files that were already checked stay, so the next try only downloads the rest.",
                    () => _ = RunTensorRtDownloadAsync(plan));
            }
            catch (TensorRtInUseException ex)
            {
                Trt.SetRow(activeRow, RowState.Failed, "In use");
                ShowTrtError("Restart Whales first", ex.Message, RestartWhales, "Restart Whales");
            }
            catch (Exception ex)
            {
                Trt.SetRow(activeRow, RowState.Failed, "Failed");
                LogManager.Log(LogManager.LogLevel.Error, $"TensorRT setup failed: {ex}");
                ShowTrtError("Setup stopped", ex.Message, () => _ = RunTensorRtDownloadAsync(plan));
            }
            finally
            {
                _trtCopying = false;
                _trtCts?.Dispose();
                _trtCts = null;
                if (Trt.IsOpen && !Trt.IsShown) Trt.Show();   // show the result even if it was hidden
                RefreshEngineRow();   // a cancelled or failed download can leave TensorRT not set up
            }
        }

        /// <summary>A step done once per file: spinning while it runs, "2 of 4 files" between files, ticked when every file is through.</summary>
        private void SetTrtStepRow(string key, bool active, int done, int count, string doneText)
        {
            if (done >= count) Trt.SetRow(key, RowState.Done, doneText);
            else if (active) Trt.SetRow(key, RowState.Active, $"File {done + 1} of {count}");
            else Trt.SetRow(key, RowState.Waiting, done > 0 ? $"{done} of {count} files" : "");
        }

        #endregion

        #region A folder the user downloaded

        private void ChooseTensorRtFolder()
        {
            if (_trtCopying) return;
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the folder you unzipped TensorRT into", Multiselect = false };
            if (dialog.ShowDialog(this) != true || string.IsNullOrEmpty(dialog.FolderName)) return;
            _ = RunTensorRtCopyAsync(dialog.FolderName);
        }

        private async Task RunTensorRtCopyAsync(string folder)
        {
            if (_trtCopying) return;
            _trtCopying = true;
            _trtCts = new CancellationTokenSource();
            var token = _trtCts.Token;

            Trt.Show();
            Trt.SetBadge("", TrtBadge.Progress);
            Trt.Title = "Setting up TensorRT";
            Trt.Text = "Checking the TensorRT files and copying the ones Whales needs. This takes a minute.";
            Trt.SetExtra(null);
            Trt.ClearRows();
            Trt.AddRow("check", "Check the TensorRT files", ShortDir(folder), RowState.Active);
            Trt.AddRow("copy", "Copy them for Whales", "", RowState.Waiting);
            Trt.AddRow("test", "Load TensorRT", "", RowState.Waiting);
            Trt.SetNote("", null);
            Trt.SetOverall(0);
            Trt.Footer = "";
            Trt.SetButtons(("Cancel", false, () => _trtCts?.Cancel()));

            string? activeRow = "check";
            try
            {
                var (source, problem) = await Task.Run(() => (TensorRtSetup.Inspect(folder, out string? p), p));
                if (source == null)
                {
                    Trt.SetRow("check", RowState.Failed, "Can't be used");
                    ShowTrtError("That folder can't be used", problem ?? "No TensorRT 10 files found there.", ChooseTensorRtFolder, "Choose another folder");
                    return;
                }
                Trt.SetRow("check", RowState.Done, $"TensorRT {source.VersionText} · {source.Files.Count} files");

                long need = source.TotalBytes + 200_000_000, free = TensorRtSetup.FreeSpace();
                if (free < need)
                {
                    Trt.SetRow("copy", RowState.Failed, "Not enough space");
                    ShowTrtError("Not enough free space",
                        $"Copying TensorRT needs about {CudaSetup.Mb(need)} free on the drive of {TensorRtSetup.InstallRoot}, and it has {CudaSetup.Mb(free)}.",
                        () => _ = RunTensorRtCopyAsync(folder));
                    return;
                }

                activeRow = "copy";
                Trt.SetRow("copy", RowState.Active, $"0 of {CudaSetup.Mb(source.TotalBytes)}");
                var progress = new Progress<(string File, long Done, long Total)>(p =>
                {
                    Trt.SetRow("copy", RowState.Active, $"{p.File} · {CudaSetup.Mb(p.Done)} of {CudaSetup.Mb(p.Total)}");
                    Trt.SetOverall(p.Total > 0 ? 0.9 * p.Done / p.Total : 0);
                });
                await TensorRtSetup.CopyAsync(source, progress, token);
                Trt.SetRow("copy", RowState.Done, $"{CudaSetup.Mb(source.TotalBytes)} in {ShortDir(TensorRtSetup.InstallBin)}");
                Trt.SetButtons();

                activeRow = "test";
                await FinishTrtSetupAsync();
            }
            catch (OperationCanceledException)
            {
                if (activeRow != null) Trt.SetRow(activeRow, RowState.Failed, "Cancelled");
                ShowTrtError("Setup cancelled", "Nothing that was half copied is used. Try again when you're ready.", () => _ = RunTensorRtCopyAsync(folder));
            }
            catch (TensorRtInUseException ex)
            {
                if (activeRow != null) Trt.SetRow(activeRow, RowState.Failed, "In use");
                ShowTrtError("Restart Whales first", ex.Message, RestartWhales, "Restart Whales");
            }
            catch (Exception ex)
            {
                if (activeRow != null) Trt.SetRow(activeRow, RowState.Failed, "Failed");
                LogManager.Log(LogManager.LogLevel.Error, $"TensorRT setup failed: {ex}");
                ShowTrtError("Setup stopped", ex.Message, () => _ = RunTensorRtCopyAsync(folder));
            }
            finally
            {
                _trtCopying = false;
                _trtCts?.Dispose();
                _trtCts = null;
                RefreshEngineRow();   // a cancelled or failed copy can leave TensorRT not set up
            }
        }

        #endregion

        #region Finishing

        /// <summary>Both ways of setting up end here: the files are checked and loaded, then the done screen.</summary>
        private async Task FinishTrtSetupAsync()
        {
            Trt.SetRow("test", RowState.Active, "Loading…");
            Trt.Footer = "";
            var check = TensorRtSetup.Check();
            var (testProblem, needsRestart, loaded) = check.Ready
                ? await Task.Run(() => (TensorRtSetup.Test(check, out bool restart, out string? version), restart, version))
                : (check.Problem, false, (string?)null);
            if (needsRestart)
            {
                Trt.SetRow("test", RowState.Skipped, "After a restart");
                ShowTrtError("Restart Whales to use TensorRT",
                    "TensorRT is set up. Whales already had another copy of some of its files open, so it picks up the new ones after a restart.",
                    RestartWhales, "Restart Whales");
                return;
            }
            if (testProblem != null)
            {
                Trt.SetRow("test", RowState.Failed, "Didn't load");
                ShowTrtError("TensorRT doesn't load", testProblem);
                return;
            }
            Trt.SetRow("test", RowState.Done, loaded != null ? $"TensorRT {loaded} loads" : "It loads");
            Trt.SetOverall(1);
            RefreshEngineRow();
            ShowTrtDone(check);
        }

        private void ShowTrtDone(TensorRtCheck check)
        {
            Trt.SetBadge("✓", TrtBadge.Done);
            Trt.Title = "TensorRT is set up";
            bool inUse = EngineSettings.UseTensorRt;
            Trt.Text = $"TensorRT {check.VersionText} is ready. " +
                       (inUse ? "It's the chosen engine, so it's used the next time the model loads." : "Pick it as the Engine on the Performance page, or switch to it now.") +
                       "\n\nThe first time a model loads with TensorRT it's optimized for your card, which takes a few minutes. After that it loads quickly.";
            Trt.SetBar(1);
            Trt.Footer = "";
            if (inUse) Trt.SetButtons(("Close", true, CloseTrtOverlay));
            else Trt.SetButtons(("Use TensorRT now", true, () => { CloseTrtOverlay(); _ = UseTensorRtAsync(); }), ("Close", false, CloseTrtOverlay));
        }

        private void ShowTrtError(string title, string text, Action? retry = null, string retryLabel = "Try again")
        {
            Trt.SetBadge("!", TrtBadge.Warning);
            Trt.Title = title;
            Trt.Text = text;
            Trt.SetBar(null);
            Trt.Footer = "";
            var buttons = new List<(string, bool, Action)>();
            if (retry != null) buttons.Add((retryLabel, true, retry));
            buttons.Add(("Close", retry == null, CloseTrtOverlay));
            Trt.SetButtons(buttons.ToArray());
        }

        private void CloseTrtOverlay()
        {
            if (!Trt.IsOpen) return;
            if (_trtCopying) { Trt.Hide(); return; }
            Trt.Close();
        }

        #endregion
    }
}
