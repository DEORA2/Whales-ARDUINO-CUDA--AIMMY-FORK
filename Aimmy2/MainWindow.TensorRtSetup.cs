using Whales2.Other;
using Whales2.UILibrary;
using Other;
using System.Windows;
using System.Windows.Controls;
using Visuality;
using RowState = Whales2.UILibrary.StepOverlay.RowState;
using TrtBadge = Whales2.UILibrary.StepOverlay.BadgeMode;

namespace Whales2
{
    /// <summary>
    /// TensorRT setup (CUDA build). Whales can't download TensorRT (NVIDIA's Windows zip needs their licence accepted on
    /// their site and has no published checksum), so this explains the download, then checks the folder the user
    /// unzipped and copies the DLLs ONNX Runtime needs into Whales' own folder.
    /// </summary>
    public partial class MainWindow
    {
        private StepOverlay? _trtUi;
        private StepOverlay Trt => _trtUi ??= new StepOverlay(this, () => (Panel)Content);
        private bool _trtCopying;
        private CancellationTokenSource? _trtCts;

        /// <summary>Models page → Set up TensorRT, and the button on the "CUDA is set up" screen.</summary>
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
            if (cuda.State is not (CudaState.Ready or CudaState.NotOnPath)) { RenderTrtNeedsCuda(); return; }

            var check = TensorRtSetup.Check();
            if (check.Ready) RenderTrtReady(check);
            else RenderTrtOffer(check);
        }

        private void RenderTrtOffer(TensorRtCheck check)
        {
            Trt.Show();
            Trt.SetBadge("TRT", TrtBadge.Info);
            Trt.Title = "Set up TensorRT";
            Trt.Text = "TensorRT optimizes the model for your NVIDIA card and often runs it faster than CUDA. " +
                       "NVIDIA only offers it after you accept their licence on their site, so Whales can't download it for you. Three steps:";
            Trt.ClearRows();
            Trt.AddRow("download", "Download TensorRT 10 for Windows and CUDA 12", "the zip, 10.9 or a newer 10.x", RowState.Waiting);
            Trt.AddRow("unzip", "Unzip it anywhere", "", RowState.Waiting);
            Trt.AddRow("pick", "Choose the unzipped folder here", "", RowState.Waiting);
            bool foundBroken = check.Problem != null && check.Problem != "TensorRT isn't set up.";
            Trt.SetNote(
                (foundBroken ? $"Found TensorRT that can't be used: {check.Problem}\n\n" : "") +
                $"Whales checks the files and copies the ones it needs to {ShortDir(TensorRtSetup.InstallBin)} (they're large); " +
                "the folder you pick isn't changed. TensorRT is NVIDIA's software under NVIDIA's licence.",
                foundBroken ? StepOverlay.Amber : null);
            Trt.SetBar(null);
            Trt.Footer = "";
            Trt.SetButtons(
                ("Open NVIDIA's page", false, () => OpenUrl(TensorRtSetup.DownloadPage)),
                ("Choose the unzipped folder", true, ChooseTensorRtFolder),
                ("Close", false, CloseTrtOverlay));
        }

        private void RenderTrtReady(TensorRtCheck check)
        {
            Trt.Show();
            Trt.SetBadge("✓", TrtBadge.Done);
            Trt.Title = "TensorRT is set up";
            bool inUse = EngineSettings.UseTensorRt;
            Trt.Text = $"TensorRT {check.VersionText} is ready" + (check.OwnCopy ? " in Whales' own folder." : ", found on your PATH.") +
                       (inUse ? " It's the chosen engine." : " Pick it as the Engine on the Models page, or switch to it here.") +
                       "\n\nThe first time a model loads with TensorRT it's optimized for your card, which takes a few minutes. After that it loads quickly.";
            Trt.ClearRows();
            Trt.AddRow("found", $"TensorRT {check.VersionText}", ShortDir(check.Folder ?? ""), RowState.Done);
            Trt.SetNote("", null);
            Trt.SetBar(null);
            Trt.Footer = "";
            var buttons = new List<(string, bool, Action)>();
            if (!inUse) buttons.Add(("Use TensorRT now", true, () => { CloseTrtOverlay(); _ = UseTensorRtAsync(); }));
            buttons.Add(("Choose another folder", false, ChooseTensorRtFolder));
            buttons.Add(("Close", inUse, CloseTrtOverlay));
            Trt.SetButtons(buttons.ToArray());
        }

        private void RenderTrtNeedsCuda()
        {
            Trt.Show();
            Trt.SetBadge("!", TrtBadge.Warning);
            Trt.Title = "Set up CUDA first";
            Trt.Text = "TensorRT runs on top of CUDA 12 and cuDNN 9, and they aren't ready on this PC yet. Set them up first, then come back here.";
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
            Trt.ClearRows();
            Trt.SetNote("", null);
            Trt.SetBar(null);
            Trt.Footer = "";
            Trt.SetButtons(("Close", true, CloseTrtOverlay));
        }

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
                Trt.SetRow("check", RowState.Done, $"TensorRT {source.Version.ToString(3)} · {source.Files.Count} files");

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
                Trt.SetRow("test", RowState.Active, "Loading…");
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
            catch (OperationCanceledException)
            {
                if (activeRow != null) Trt.SetRow(activeRow, RowState.Failed, "Cancelled");
                ShowTrtError("Setup cancelled", "Nothing that was half copied is used. Try again when you're ready.", () => _ = RunTensorRtCopyAsync(folder));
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
            }
        }

        private void ShowTrtDone(TensorRtCheck check)
        {
            Trt.SetBadge("✓", TrtBadge.Done);
            Trt.Title = "TensorRT is set up";
            bool inUse = EngineSettings.UseTensorRt;
            Trt.Text = $"TensorRT {check.VersionText} is ready. " +
                       (inUse ? "It's the chosen engine, so it's used the next time the model loads." : "Pick it as the Engine on the Models page, or switch to it now.") +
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
    }
}
