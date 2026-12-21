using Whales2.AILogic;
using Whales2.Class;
using Whales2.Other;
using Other;
using Visuality;
using Whales2.UILibrary;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using IOPath = System.IO.Path;
using RowState = Whales2.UILibrary.StepOverlay.RowState;
using CudaBadge = Whales2.UILibrary.StepOverlay.BadgeMode;

namespace Whales2
{
    /// <summary>
    /// CUDA / cuDNN setup: on start, finds the DLLs ONNX Runtime's CUDA provider needs and puts installed ones on
    /// PATH before the model loads. When they're missing it offers a headless install (NVIDIA's redistributable
    /// files into a per-user folder, added to the user PATH) shown in an animated overlay, then moves the model
    /// onto CUDA.
    /// </summary>
    public partial class MainWindow
    {
        private const string CudaToggleKey = "Set Up CUDA On Start";
        private static readonly Color CudaAmber = StepOverlay.Amber;

        private CudaCheck? _cudaCheckAtStart;
        private bool _cudaSetupRunning;
        private CancellationTokenSource? _cudaCts;
        // The fix for a model on the CPU is offered once per run (at start, or when a model first falls back)
        private bool _cpuFallbackOffered;

        /// <summary>The Engine chip's colour while the model runs on the CPU (or partly): many times slower.</summary>
        private static readonly SolidColorBrush SlowEngineBrush = CreateSlowEngineBrush();

        private static SolidColorBrush CreateSlowEngineBrush()
        {
            var brush = new SolidColorBrush(StepOverlay.Amber);
            brush.Freeze();
            return brush;
        }

        private StepOverlay? _cudaUi;
        private StepOverlay Cuda => _cudaUi ??= new StepOverlay(this, () => (Panel)Content);
        private double _cudaOverall => _cudaUi?.Overall ?? 0;

        #region Start-up

        /// <summary>First thing on start, before any model loads: installed-but-not-on-PATH DLLs go on this process's PATH.</summary>
        private void PrepareCudaOnStart()
        {
            if (AppInfo.IsDirectML) return;   // the DirectML build doesn't use CUDA
            try
            {
                var check = CudaSetup.Check();
                _cudaCheckAtStart = check;
                if (check.State == CudaState.NotOnPath)
                    CudaSetup.AddToProcessPath(check.DirsToAdd);
                LogManager.Log(LogManager.LogLevel.Info,
                    $"CUDA check: {check.State}, driver {check.DriverVersion ?? "none"}" +
                    (check.Missing.Count > 0 ? $", missing {string.Join(", ", check.Missing)}" : "") +
                    (check.WrongBuildCudnnDirs.Count > 0 ? $", cuDNN of another CUDA version in {string.Join("; ", check.WrongBuildCudnnDirs)}" : "") +
                    (check.DirsToAdd.Count > 0 ? $", added to PATH for this session: {string.Join("; ", check.DirsToAdd)}" : ""));
            }
            catch (Exception ex)
            {
                LogManager.Log(LogManager.LogLevel.Warning, $"CUDA check failed: {ex.Message}");
            }
        }

        /// <summary>After the window is up: saves the PATH fix, or offers to set CUDA up.</summary>
        private async Task CudaSetupOnStartAsync()
        {
            var check = _cudaCheckAtStart;
            if (AppInfo.IsDirectML || check == null || !Dictionary.toggleState.TryGetValue(CudaToggleKey, out var on) || on != true) return;
            await Task.Delay(800);   // let the window settle first
            // Never over another card (What's new, an update): wait for it, then skip if a CUDA screen was offered meanwhile
            for (int i = 0; i < 240 && OverlayShown(); i++) await Task.Delay(500);
            if (OverlayShown() || _cudaSetupRunning || (_cpuFallbackOffered && check.State != CudaState.NotOnPath)) return;
            // A card this build can't use: setting CUDA up wouldn't help, the DirectML build would
            if (check.State != CudaState.NoNvidiaGpu && TooOldCardMessage() is { } tooOld)
            {
                _cpuFallbackOffered = true;
                RenderCudaGpuTooOld(tooOld);
                return;
            }
            switch (check.State)
            {
                case CudaState.NotOnPath:
                    await RunCudaPathFixAsync(check, autoClose: true);
                    break;
                case CudaState.Missing:
                case CudaState.DriverTooOld:
                case CudaState.NoDriver:
                case CudaState.NoNvidiaGpu:
                    _cpuFallbackOffered = true;
                    ShowCudaOverlay(check, fromStart: true);
                    break;
            }
        }

        /// <summary>Why the card CUDA would use is too old for this CUDA build, or null (fine, or no NVIDIA driver to ask).</summary>
        private static string? TooOldCardMessage()
        {
            try { return CudaDevices.TooOldForCuda(CudaDevices.Resolve(EngineSettings.GpuKey).Device); }
            catch { return null; }
        }

        /// <summary>
        /// A model just fell back to the CPU in the CUDA build: once per run, open the screen with the fix (set up CUDA,
        /// update the driver, or switch to the DirectML build). With "Set up CUDA on start" turned off, only a notice.
        /// </summary>
        private void OfferCpuFallbackFix()
        {
            if (_cpuFallbackOffered || AppInfo.IsDirectML) return;
            if (OverlayShown() || _cudaSetupRunning) return;   // another card is up (or a setup runs): try again after it closes
            _cpuFallbackOffered = true;

            string reason = AIManager.CpuFallbackReason ?? "CUDA couldn't run the model.";
            bool mayAsk = Dictionary.toggleState.TryGetValue(CudaToggleKey, out var on) && on == true;
            if (!mayAsk)
            {
                new NoticeBar($"The model runs on the CPU, many times slower. {reason} Click the Engine chip to fix it.", 9000).Show();
                return;
            }
            switch (AIManager.CpuFallback)
            {
                case CpuFallbackKind.NoNvidiaGpu: RenderCudaNoGpu(); break;
                case CpuFallbackKind.GpuTooOld: RenderCudaGpuTooOld(reason); break;
                default: ShowCudaOverlay(CudaSetup.Check(), fromStart: false); break;
            }
        }

        /// <summary>Performance → Check CUDA and cuDNN, and a click on the Engine chip.</summary>
        internal void OpenCudaSetup()
        {
            if (AppInfo.IsDirectML)
            {
                RenderDirectMLInfo();
                return;
            }
            if (Cuda.IsOpen)
            {
                Cuda.Show();   // a setup running in the background: show it again
                return;
            }
            var check = CudaSetup.Check();
            // Found folders that only this session's PATH has (the start-up fix wasn't saved): offer to save them
            if (check.State == CudaState.Ready && _cudaCheckAtStart is { State: CudaState.NotOnPath } start &&
                start.DirsToAdd.Any(d => !CudaSetup.OnSavedPath(d)))
                check = start;
            ShowCudaOverlay(check, fromStart: false);
        }

        private void ShowCudaOverlay(CudaCheck check, bool fromStart)
        {
            // An NVIDIA card too old for this build: no CUDA setup or driver update makes it run
            if (check.State != CudaState.NoNvidiaGpu && TooOldCardMessage() is { } tooOld)
            {
                RenderCudaGpuTooOld(tooOld);
                return;
            }
            switch (check.State)
            {
                case CudaState.Missing: RenderCudaOffer(check); break;
                case CudaState.NotOnPath: _ = RunCudaPathFixAsync(check, autoClose: false); break;
                case CudaState.DriverTooOld:
                case CudaState.NoDriver: RenderCudaDriver(check); break;
                case CudaState.NoNvidiaGpu: RenderCudaNoGpu(); break;
                default: RenderCudaReady(check); break;
            }
        }

        #endregion

        #region Screens

        /// <summary>The DirectML build's Engine chip: what this build runs on, and how to get the CUDA one.</summary>
        private void RenderDirectMLInfo()
        {
            Cuda.Show();
            bool running = FileManager.AIManager?.IsRunning == true;
            string provider = running ? AIManager.ExecutionProvider : "";
            SetCudaBadge("DX12", provider == "CPU" ? CudaBadge.Warning : CudaBadge.Info);
            Cuda.Title = "DirectML build";
            Cuda.Text = "This copy of Whales runs the model with DirectML, on any DirectX 12 graphics card (NVIDIA, AMD or Intel). " +
                        "It doesn't use CUDA, so there's nothing extra to install.\n\n" +
                        (provider == "DirectML" && AIManager.DirectMLAdapterName is { } adapter ? $"The model is running on {adapter}."
                         : provider == "CPU" ? "DirectML couldn't start on this PC, so the model is running on the CPU. The log says why; updating your graphics driver often helps."
                         : "Load a model on the Models page and it runs on your graphics card.");
            ClearCudaRows();
            SetCudaNote("Want the CUDA build instead (NVIDIA cards only)? Switch to it here or in Performance → Switch build.", null);
            SetCudaBar(null);
            Cuda.Footer = $"Whales v{AppInfo.Version}, DirectML build";
            SetCudaButtons(("Switch to CUDA", false, () => { CloseCudaOverlay(); _ = SwitchBuildAsync(); }), ("Close", true, CloseCudaOverlay));
        }

        private void RenderCudaOffer(CudaCheck check)
        {
            var packages = CudaSetup.PackagesFor(check.Missing);
            long download = packages.Sum(p => p.Size);
            long need = CudaSetup.SpaceStillNeeded(packages), free = CudaSetup.FreeSpace();
            string drive = IOPath.GetPathRoot(CudaSetup.InstallRoot)?.TrimEnd('\\') ?? "C:";

            Cuda.Show();
            SetCudaBadge("CUDA", CudaBadge.Info);
            Cuda.Title = "Set up CUDA for your GPU";
            // A cuDNN that is there but built for CUDA 12 isn't "not on this PC": say why it can't be used
            string wrongBuild = check.WrongBuildCudnnDirs.Count > 0
                ? $" (the cuDNN 9 in {ShortDir(check.WrongBuildCudnnDirs[0])} is {AIManager.CudnnBuildName(check.WrongBuildCudnnDirs[0])}, which this version can't use)"
                : "";
            Cuda.Text =
                "Whales runs the AI model on your NVIDIA GPU with CUDA 13 and cuDNN 9. " +
                (check.Found.Count > 0 ? "Some of their files aren't on this PC" : "They aren't on this PC") + wrongBuild +
                ", so the model runs on the CPU, which is much slower.\n\n" +
                $"Whales can set them up for you now: it downloads NVIDIA's files (about {CudaSetup.Mb(download)}), checks them against NVIDIA's checksums " +
                "and adds them to your PATH. No installer windows and no admin rights needed.";
            ClearCudaRows();
            foreach (var p in packages) AddCudaRow(p.Key, p.Label, CudaSetup.Mb(p.Size), RowState.Waiting);
            AddCudaRow("path", "Add to your PATH", "", RowState.Waiting);
            AddCudaRow("gpu", "Check your GPU", "", RowState.Waiting);
            long? oldCopy = CudaSetup.LegacyCopySize();
            SetCudaNote($"Goes in {CudaSetup.InstallRoot}. Needs about {CudaSetup.Mb(need)} free on {drive} ({CudaSetup.Mb(free)} free). " +
                        "These are NVIDIA's files under NVIDIA's licence (CUDA Toolkit EULA, cuDNN licence); setting them up means you accept it." +
                        (oldCopy is long size ? $"\n\nThe CUDA 12 copy an earlier Whales set up ({ShortDir(CudaSetup.LegacyRoot)}, {CudaSetup.Mb(size)}) " +
                                                "isn't used by this version: you can remove it." : ""),
                        free < need ? CudaAmber : (Color?)null);
            SetCudaBar(null);
            Cuda.Footer = "";
            var buttons = new List<(string, bool, Action)>
            {
                ("Set up now", true, () => _ = RunCudaInstallAsync(check, packages)),
                ("Switch to DirectML", false, SwitchToDirectMLFromCuda),
                ("Not now", false, CloseCudaOverlay),
                ("Don't ask again", false, () =>
                {
                    TurnOffCudaOnStart();
                    CloseCudaOverlay();
                    new NoticeBar("Turn \"Set up CUDA on start\" on again any time on the Performance page.", 4000).Show();
                })
            };
            if (LegacyCudaButton(() => RenderCudaOffer(CudaSetup.Check())) is { } remove) buttons.Insert(1, remove);
            SetCudaButtons(buttons.ToArray());
        }

        /// <summary>
        /// "Remove the old CUDA 12 copy" when an earlier Whales' CUDA 12 copy is still there (null otherwise): this version
        /// can't use it. <paramref name="after"/> redraws the screen once it's gone.
        /// </summary>
        private (string, bool, Action)? LegacyCudaButton(Action after) =>
            CudaSetup.LegacyCopySize() is long size
                ? ($"Remove the old CUDA 12 copy ({CudaSetup.Mb(size)})", false, () => _ = RemoveLegacyCudaCopyAsync(after))
                : null;

        private async Task RemoveLegacyCudaCopyAsync(Action after)
        {
            long left;
            try { left = await Task.Run(CudaSetup.RemoveLegacyCopy); }
            catch (Exception ex)
            {
                LogManager.Log(LogManager.LogLevel.Warning, $"Removing the old CUDA 12 copy failed: {ex.Message}");
                new NoticeBar($"Couldn't remove the old CUDA 12 copy: {ex.Message}", 6000).Show();
                return;
            }
            LogManager.Log(LogManager.LogLevel.Info, $"Removed the old CUDA 12 copy in {CudaSetup.LegacyRoot}" + (left > 0 ? $", except {CudaSetup.Mb(left)} in use" : ""));
            new NoticeBar(left > 0
                ? $"Removed the old CUDA 12 copy, except {CudaSetup.Mb(left)} of files in use (an older Whales may still have them open)."
                : "Removed the old CUDA 12 copy.", 5000).Show();
            after();
        }

        /// <summary>The DirectML build runs on any DirectX 12 card with nothing to install: the way out when CUDA can't be.</summary>
        private void SwitchToDirectMLFromCuda()
        {
            CloseCudaOverlay();
            _ = SwitchBuildAsync();
        }

        private void RenderCudaDriver(CudaCheck check)
        {
            Cuda.Show();
            SetCudaBadge("!", CudaBadge.Warning);
            bool tooOld = check.State == CudaState.DriverTooOld;
            Cuda.Title = tooOld ? "Update your NVIDIA driver" : "Install your NVIDIA driver";
            Cuda.Text = tooOld
                ? $"CUDA 13 needs NVIDIA driver {CudaSetup.MinDriver:0} or newer, and this PC has {check.DriverVersion}. " +
                  "Whales can't update the driver for you: install the latest one from NVIDIA (or with the NVIDIA App), then restart Whales."
                : "Your NVIDIA GPU's driver isn't installed, so CUDA can't run and the model uses the CPU. " +
                  "Install the driver from NVIDIA (or with the NVIDIA App), then restart Whales.";
            ClearCudaRows();
            SetCudaNote("Or use the DirectML build: it runs on your graphics card without CUDA.", null);
            SetCudaBar(null);
            Cuda.Footer = "";
            SetCudaButtons(
                ("Get the driver", true, () => OpenUrl("https://www.nvidia.com/en-us/drivers/")),
                ("Switch to DirectML", false, SwitchToDirectMLFromCuda),
                ("Not now", false, CloseCudaOverlay),
                ("Don't ask again", false, () => { TurnOffCudaOnStart(); CloseCudaOverlay(); }));
        }

        private void TurnOffCudaOnStart()
        {
            Dictionary.toggleState[CudaToggleKey] = false;
            if (toggleInstances.TryGetValue(CudaToggleKey, out var toggle)) UpdateToggleUI(toggle, false);
        }

        private void RenderCudaNoGpu()
        {
            Cuda.Show();
            SetCudaBadge("CPU", CudaBadge.Warning);
            Cuda.Title = "No NVIDIA GPU found";
            Cuda.Text = "This is the CUDA build of Whales, and CUDA needs an NVIDIA graphics card, so the model runs on the CPU: " +
                        "usually 10 to 40 times slower.\n\n" +
                        "The DirectML build runs the model on your graphics card (AMD, Intel or NVIDIA) with nothing to install. " +
                        "Switching keeps your settings, configs and models.";
            ClearCudaRows();
            SetCudaNote("", null);
            SetCudaBar(null);
            Cuda.Footer = "";
            SetCudaButtons(
                ("Switch to DirectML", true, SwitchToDirectMLFromCuda),
                ("Not now", false, CloseCudaOverlay),
                ("Don't ask again", false, () => { TurnOffCudaOnStart(); CloseCudaOverlay(); }));
        }

        /// <summary>An NVIDIA card older than this CUDA build supports (CudaDevices.RunsCudaBuild): only DirectML uses it.</summary>
        private void RenderCudaGpuTooOld(string reason)
        {
            Cuda.Show();
            SetCudaBadge("CPU", CudaBadge.Warning);
            Cuda.Title = "Your graphics card isn't supported by the CUDA build";
            bool modelOnCpu = FileManager.AIManager?.IsRunning == true && AIManager.ExecutionProvider == "CPU";
            Cuda.Text = reason + (modelOnCpu ? "\n\nUntil you switch, the model runs on the CPU, usually 10 to 40 times slower." : "") +
                        "\n\nSwitching to the DirectML build keeps your settings, configs and models.";
            ClearCudaRows();
            SetCudaNote("Setting up CUDA or updating the driver doesn't change this: the CUDA build has no code for this card.", null);
            SetCudaBar(null);
            Cuda.Footer = "";
            SetCudaButtons(
                ("Switch to DirectML", true, SwitchToDirectMLFromCuda),
                ("Not now", false, CloseCudaOverlay),
                ("Don't ask again", false, () => { TurnOffCudaOnStart(); CloseCudaOverlay(); }));
        }

        private void RenderCudaReady(CudaCheck check)
        {
            Cuda.Show();
            bool cpu = FileManager.AIManager != null && AIManager.ExecutionProvider == "CPU";
            // The files are there, but CUDA failed on this model: say that, not "set up" with a tick
            bool failed = cpu && AIManager.CpuFallbackReason != null;
            // ONNX Runtime couldn't load cuDNN earlier in this run and never tries again: the files are there now, so a
            // restart is the fix, not another copy
            bool restartFixes = failed && AIManager.CudnnChangedSinceFailure(check);
            SetCudaBadge(failed ? "!" : "✓", failed ? CudaBadge.Warning : CudaBadge.Done);
            Cuda.Title = failed ? "CUDA didn't start" : "CUDA is set up";
            Cuda.Text = failed
                ? $"{AIManager.CpuFallbackReason}\n\nSo the model runs on the CPU, usually 10 to 40 times slower. " +
                  $"CUDA 13 and cuDNN 9 were found, and your NVIDIA driver is {check.DriverVersion}." +
                  (restartFixes ? "\n\nONNX Runtime only looks for cuDNN once per run: restart Whales to use the files found now." : "")
                : $"CUDA 13 and cuDNN 9 are on your PATH, and your NVIDIA driver is {check.DriverVersion}." +
                  (cpu ? "\n\nThe model is still running on the CPU: switch it to CUDA below." : "");
            ClearCudaRows();
            foreach (var group in check.Found.GroupBy(f => IOPath.GetDirectoryName(f.Value) ?? "", StringComparer.OrdinalIgnoreCase))
            {
                bool cudnn = group.Any(f => f.Key.StartsWith("cudnn", StringComparison.OrdinalIgnoreCase));
                bool cuda = group.Any(f => !f.Key.StartsWith("cudnn", StringComparison.OrdinalIgnoreCase));
                string what = cuda && cudnn ? "CUDA 13 and cuDNN 9" : cudnn ? "cuDNN 9" : "CUDA 13";
                AddCudaRow("found:" + group.Key, what, ShortDir(group.Key), RowState.Done);
            }
            SetCudaNote("", null);
            SetCudaBar(null);
            Cuda.Footer = "";
            var buttons = new List<(string, bool, Action)>();
            // Offer Whales' own copy only when it isn't the one already in use. After a failure it's the likeliest fix
            // when ONNX Runtime couldn't load the files found (another copy that doesn't match)
            bool usingOwn = check.Found.Values.All(f => f.StartsWith(CudaSetup.InstallBin, StringComparison.OrdinalIgnoreCase));
            bool ownCopyHelps = failed && !restartFixes && !usingOwn && !AIManager.CudaProviderLoaded;
            if (restartFixes) buttons.Add(("Restart Whales", true, RestartWhales));
            if (ownCopyHelps) buttons.Add(("Install Whales' own copy", true, () => _ = RunCudaInstallAsync(check, CudaSetup.Packages.ToList())));
            if (cpu && !restartFixes) buttons.Add((failed ? "Try CUDA again" : "Switch the model to CUDA", !failed, () => _ = SwitchToCudaFromReadyAsync()));
            if (failed) buttons.Add(("Switch to DirectML", !ownCopyHelps && !restartFixes, SwitchToDirectMLFromCuda));
            buttons.Add(("Close", !cpu, CloseCudaOverlay));
            if (!usingOwn && !ownCopyHelps) buttons.Add(("Install Whales' own copy", false, () => _ = RunCudaInstallAsync(check, CudaSetup.Packages.ToList())));
            buttons.Add(("Set up TensorRT", false, () => { CloseCudaOverlay(); OpenTensorRtSetup(); }));
            if (LegacyCudaButton(() => RenderCudaReady(CudaSetup.Check())) is { } remove) buttons.Add(remove);
            SetCudaButtons(buttons.ToArray());
        }

        private async Task SwitchToCudaFromReadyAsync()
        {
            SetCudaButtons();
            AddCudaRow("model", "Switch the model to CUDA", "Loading…", RowState.Active);
            await FinishWithModelAsync();
        }

        #endregion

        #region Running

        /// <summary>Installed CUDA / cuDNN that isn't on PATH: put it there (this process got it at start already).</summary>
        private async Task RunCudaPathFixAsync(CudaCheck check, bool autoClose)
        {
            Cuda.Show();
            SetCudaBadge("", CudaBadge.Progress);
            Cuda.Title = "Setting up CUDA";
            Cuda.Text = "CUDA 13 and cuDNN 9 are installed, but Windows can't find them because they aren't on your PATH. Adding them.";
            ClearCudaRows();
            foreach (var dir in check.DirsToAdd)
            {
                var dlls = check.Found.Where(f => string.Equals(IOPath.GetDirectoryName(f.Value), dir, StringComparison.OrdinalIgnoreCase)).Select(f => f.Key).ToList();
                bool cudnn = dlls.Any(d => d.StartsWith("cudnn", StringComparison.OrdinalIgnoreCase));
                bool cuda = dlls.Any(d => !d.StartsWith("cudnn", StringComparison.OrdinalIgnoreCase));
                AddCudaRow("found:" + dir, cuda && cudnn ? "Found CUDA 13 and cuDNN 9" : cudnn ? "Found cuDNN 9" : "Found CUDA 13", ShortDir(dir), RowState.Waiting);
            }
            AddCudaRow("path", "Add to your PATH", "", RowState.Waiting);
            SetCudaNote("", null);
            SetCudaBar(0);
            Cuda.Footer = "";
            SetCudaButtons();

            // A short reveal, one row at a time
            int i = 0, rows = check.DirsToAdd.Count + 1;
            foreach (var dir in check.DirsToAdd)
            {
                SetCudaRow("found:" + dir, RowState.Active, null);
                await Task.Delay(350);
                SetCudaRow("found:" + dir, RowState.Done, null);
                SetCudaOverall(++i / (double)rows);
            }

            SetCudaRow("path", RowState.Active, "Saving for your user account…");
            try
            {
                CudaSetup.AddToProcessPath(check.DirsToAdd);
                var added = await Task.Run(() => CudaSetup.AddToUserPath(check.DirsToAdd));
                SetCudaRow("path", RowState.Done, added.Count > 0 ? "Added for your user account" : "Already there");
                SetCudaOverall(1);
            }
            catch (Exception ex)
            {
                SetCudaRow("path", RowState.Failed, ex.Message);
                ShowCudaError("Couldn't save the PATH", $"Whales uses CUDA for now, but Windows' PATH couldn't be changed: {ex.Message}");
                return;
            }

            bool needsSwitch = FileManager.AIManager != null && AIManager.ExecutionProvider == "CPU";
            if (needsSwitch)
            {
                AddCudaRow("model", "Switch the model to CUDA", "Loading…", RowState.Active);
                await FinishWithModelAsync();
                return;
            }

            ShowCudaDone("CUDA is ready", "CUDA 13 and cuDNN 9 are on your PATH, so the model runs on your GPU.");
            if (autoClose)
            {
                int shown = Cuda.Generation;
                await Task.Delay(2600);
                if (!_cudaSetupRunning && Cuda.IsOpen && Cuda.Generation == shown) CloseCudaOverlay();
            }
        }

        private async Task RunCudaInstallAsync(CudaCheck check, List<CudaPackage> packages)
        {
            if (_cudaSetupRunning) return;
            long need = CudaSetup.SpaceStillNeeded(packages), free = CudaSetup.FreeSpace();
            if (free < need)
            {
                string text = $"Setting up CUDA needs about {CudaSetup.Mb(need)} free on the drive of {CudaSetup.InstallRoot}, and it has {CudaSetup.Mb(free)}. Free some space and try again.";
                if (CudaSetup.LegacyCopySize() is long old)
                    ShowCudaError("Not enough free space",
                        text + $"\n\nThe CUDA 12 copy an earlier Whales set up ({ShortDir(CudaSetup.LegacyRoot)}, {CudaSetup.Mb(old)}) isn't used by this version.",
                        retryLabel: "Remove it and try again",
                        retry: () => _ = RemoveLegacyCudaCopyAsync(() => _ = RunCudaInstallAsync(CudaSetup.Check(), packages)));
                else
                    ShowCudaError("Not enough free space", text, retry: () => _ = RunCudaInstallAsync(check, packages));
                return;
            }

            _cudaSetupRunning = true;
            _cudaCts = new CancellationTokenSource();
            Cuda.Show();
            SetCudaBadge("0%", CudaBadge.Progress);
            Cuda.Title = "Setting up CUDA";
            Cuda.Text = "Downloading NVIDIA's CUDA 13 and cuDNN 9 files. You can keep using Whales: hide this and it carries on. The Engine chip shows how far it is; it or Performance → Check CUDA and cuDNN brings this back.";
            ClearCudaRows();
            foreach (var p in packages) AddCudaRow(p.Key, p.Label, CudaSetup.Mb(p.Size), RowState.Waiting);
            AddCudaRow("path", "Add to your PATH", "", RowState.Waiting);
            AddCudaRow("gpu", "Check your GPU", "", RowState.Waiting);
            SetCudaNote("", null);
            SetCudaOverall(0);
            Cuda.Footer = "Starting…";
            SetCudaButtons(
                ("Hide", false, Cuda.Hide),
                ("Cancel", false, () => _cudaCts?.Cancel()));

            string? activeKey = null;
            var progress = new Progress<CudaSetupProgress>(p =>
            {
                activeKey = p.Key;
                foreach (var earlier in packages.TakeWhile(x => x.Key != p.Key))
                    if (Cuda.RowStatus(earlier.Key) is string status && status != "Done" && status != "Already set up")
                        SetCudaRow(earlier.Key, RowState.Done, "Done");
                SetCudaRow(p.Key, p.Phase == CudaSetupPhase.Done ? RowState.Done : RowState.Active, p.Phase switch
                {
                    CudaSetupPhase.Resuming => "Reconnecting…",
                    _ => p.Detail
                });
                SetCudaOverall(p.Overall);
                if (p.Phase is CudaSetupPhase.Downloading && p.BytesPerSecond > 0)
                {
                    double left = (p.BytesTotal - p.BytesDone) / p.BytesPerSecond;
                    Cuda.Footer = $"{CudaSetup.Mb(p.BytesDone)} of {CudaSetup.Mb(p.BytesTotal)} · {CudaSetup.Mb((long)p.BytesPerSecond)}/s · {TimeLeft(left)}";
                }
                else if (p.Phase is CudaSetupPhase.Checking or CudaSetupPhase.Unpacking)
                    Cuda.Footer = $"{CudaSetup.Mb(p.BytesDone)} of {CudaSetup.Mb(p.BytesTotal)} downloaded";
            });

            try
            {
                await CudaSetup.InstallAsync(packages, progress, _cudaCts.Token);
                SetCudaButtons(("Hide", false, Cuda.Hide));

                activeKey = "path";
                SetCudaRow("path", RowState.Active, "Saving for your user account…");
                var dirs = new List<string> { CudaSetup.InstallBin };
                dirs.AddRange(check.DirsToAdd);
                CudaSetup.AddToProcessPath(dirs);
                var added = await Task.Run(() => CudaSetup.AddToUserPath(dirs));
                SetCudaRow("path", RowState.Done, added.Count > 0 ? "Added for your user account" : "Already there");

                activeKey = "gpu";
                SetCudaRow("gpu", RowState.Active, "Loading the DLLs…");
                Cuda.Footer = "";
                var after = CudaSetup.Check();
                bool needsRestart = false;
                string? problem = after.State == CudaState.Ready
                    ? await Task.Run(() => CudaSetup.TestGpu(after, out needsRestart))
                    : after.Missing.Count > 0 ? $"Still missing: {string.Join(", ", after.Missing)}" : $"CUDA isn't usable ({after.State}).";
                if (needsRestart)
                {
                    SetCudaRow("gpu", RowState.Skipped, "After a restart");
                    ShowCudaError("Restart Whales to use CUDA",
                        "CUDA is set up. Whales already had an older copy of some of its files open, so it picks up the new ones after a restart.",
                        retryLabel: "Restart Whales", retry: RestartWhales);
                    return;
                }
                if (problem != null)
                {
                    SetCudaRow("gpu", RowState.Failed, problem);
                    // A file just unpacked can be held for a moment (an antivirus scan): checking again often works
                    ShowCudaError("CUDA doesn't work yet", problem, retryLabel: "Check again",
                        retry: () => { var again = CudaSetup.Check(); _ = RunCudaInstallAsync(again, CudaSetup.PackagesFor(again.Missing)); });
                    return;
                }
                SetCudaRow("gpu", RowState.Done, "Your GPU works with CUDA");
                SetCudaOverall(1);

                AddCudaRow("model", "Switch the model to CUDA", "Loading…", RowState.Active);
                activeKey = "model";
                await FinishWithModelAsync();
            }
            catch (OperationCanceledException)
            {
                if (activeKey != null) SetCudaRow(activeKey, RowState.Failed, "Cancelled");
                ShowCudaError("Setup cancelled",
                    "What's downloaded so far is kept, so the next try carries on from there.",
                    retry: () => _ = RunCudaInstallAsync(check, packages));
            }
            catch (Exception ex)
            {
                if (activeKey != null) SetCudaRow(activeKey, RowState.Failed, "Failed");
                LogManager.Log(LogManager.LogLevel.Error, $"CUDA setup failed: {ex}");
                ShowCudaError("Setup stopped",
                    ex.Message + "\n\nWhat's downloaded so far is kept, so trying again carries on from there.",
                    retry: () => _ = RunCudaInstallAsync(check, packages));
            }
            finally
            {
                _cudaSetupRunning = false;
                _cudaCts?.Dispose();
                _cudaCts = null;
                if (Cuda.IsOpen && !Cuda.IsShown)
                    Cuda.Show();   // show the result even if it was hidden
                UpdateStatus();
            }
        }

        /// <summary>Reloads a model running on the CPU so it starts on CUDA, then shows the result.</summary>
        private async Task FinishWithModelAsync()
        {
            // Load one matched set before the model asks for it; a copy loaded earlier from elsewhere needs a restart
            var now = CudaSetup.Check();
            if (now.State is CudaState.Ready && now.Preload.Count > 0 &&
                CudaSetup.Preload(now.Preload).Any(p => p.Contains("already loaded")))
            {
                SetCudaRow("model", RowState.Skipped, "After a restart");
                ShowCudaError("Restart Whales to use CUDA",
                    "CUDA is set up. Whales already had an older copy of some of its files open, so it picks up the new ones after a restart.",
                    retryLabel: "Restart Whales", retry: RestartWhales);
                return;
            }

            // ONNX Runtime already failed to load cuDNN in this run, and it never tries again: new files need a restart,
            // and the same files would fail again, so offer what can change them instead
            if (AIManager.CudnnFailedThisRun)
            {
                SetCudaRow("model", RowState.Skipped, "After a restart");
                if (AIManager.CudnnChangedSinceFailure(now))
                    ShowCudaError("Restart Whales to use CUDA",
                        "CUDA is set up. Earlier in this run ONNX Runtime couldn't load cuDNN, and it only tries once per run, " +
                        "so it uses the new files after a restart.",
                        retryLabel: "Restart Whales", retry: RestartWhales);
                else if (!now.Found.Values.All(f => f.StartsWith(CudaSetup.InstallBin, StringComparison.OrdinalIgnoreCase)))
                    ShowCudaError("ONNX Runtime couldn't load cuDNN",
                        $"ONNX Runtime couldn't load the cuDNN in {ShortDir(AIManager.CudnnFailedFolder ?? "")}. Whales' own copy is known to work.",
                        retryLabel: "Install Whales' own copy", retry: () => _ = RunCudaInstallAsync(CudaSetup.Check(), CudaSetup.Packages.ToList()));
                else
                    ShowCudaError("ONNX Runtime couldn't load cuDNN",
                        "ONNX Runtime couldn't load Whales' own cuDNN. Restart Whales and try again, or switch to the DirectML build.",
                        retryLabel: "Switch to DirectML", retry: SwitchToDirectMLFromCuda);
                return;
            }

            string result = await SwitchModelToCudaAsync();
            switch (result)
            {
                case "cuda":
                    SetCudaRow("model", RowState.Done, "Running on CUDA");
                    ShowCudaDone("CUDA is ready", "Your model now runs on your GPU with CUDA.");
                    break;
                case "nomodel":
                    SetCudaRow("model", RowState.Skipped, "No model loaded");
                    ShowCudaDone("CUDA is ready", "Load a model on the Models page and it runs on your GPU.");
                    break;
                case "loading":
                    SetCudaRow("model", RowState.Skipped, "A model is still loading");
                    ShowCudaDone("CUDA is ready", "A model is still loading. The Engine chip shows CUDA once it has started.");
                    break;
                case "failed":
                    SetCudaRow("model", RowState.Failed, "Didn't start");
                    ShowCudaError("The model didn't start",
                        "CUDA is set up, but the model couldn't start on it" +
                        (AIManager.LastCudaError is { } failed ? $": {failed}" : ".") + " Pick it again on the Models page.");
                    break;
                default:
                    SetCudaRow("model", RowState.Failed, "Still on the CPU");
                    string why = AIManager.LastCudaError is { } error ? $"\n\nONNX Runtime said: {error}" : "";
                    bool usingOwn = CudaSetup.Check().Found.Values.All(f => f.StartsWith(CudaSetup.InstallBin, StringComparison.OrdinalIgnoreCase));
                    // The CUDA files loaded, but the model still couldn't run (card, driver, graphics memory): another
                    // copy of the same files can't help, so say what went wrong instead of offering a download
                    if (AIManager.CudaProviderLoaded)
                        ShowCudaError("The model still runs on the CPU",
                            (AIManager.CpuFallbackReason ?? "CUDA loaded, but the model couldn't start on it.") +
                            " Close other programs that use the graphics card and try again, or switch to the DirectML build.",
                            retryLabel: "Switch to DirectML", retry: SwitchToDirectMLFromCuda);
                    else if (usingOwn)
                        ShowCudaError("The model still runs on the CPU", "CUDA is set up, but ONNX Runtime couldn't use it." + why);
                    else
                        ShowCudaError("The model still runs on the CPU",
                            $"ONNX Runtime couldn't use the CUDA files on this PC. Whales' own copy (about {CudaSetup.Mb(CudaSetup.Packages.Sum(p => p.Size))}) is known to work." + why,
                            retryLabel: "Install Whales' own copy", retry: () => _ = RunCudaInstallAsync(CudaSetup.Check(), CudaSetup.Packages.ToList()));
                    break;
            }
        }

        private async Task<string> SwitchModelToCudaAsync()
        {
            string model = Dictionary.lastLoadedModel;
            if (FileManager.AIManager == null || string.IsNullOrEmpty(model) || model == "N/A") return "nomodel";

            // TensorRT's first load of a model builds an engine, which takes minutes, so wait longer for it
            int waitSteps = EngineSettings.UseTensorRt ? 12_000 : 600;
            for (int i = 0; i < waitSteps / 2 && FileManager.CurrentlyLoadingModel; i++) await Task.Delay(100);
            if (FileManager.CurrentlyLoadingModel) return "loading";   // never tear down a model that's still loading
            if (AIManager.ExecutionProvider is "CUDA" or "TensorRT") return "cuda";

            FileManager.CurrentlyLoadingModel = true;
            var keys = new[] { "Aim Assist", "Constant AI Tracking", "Auto Trigger", "Show Detected Player", "Show AI Confidence", "Show Tracers" };
            var saved = keys.ToDictionary(k => k, k => Dictionary.toggleState[k]);
            try
            {
                foreach (var k in keys) Dictionary.toggleState[k] = false;
                await Task.Delay(150);   // let the AI loop finish its frame
                FileManager.AIManager?.Dispose();
                FileManager.AIManager = null;
                FileManager.AIManager = new AIManager(IOPath.Combine("bin/models", model));
            }
            catch (Exception ex)
            {
                LogManager.Log(LogManager.LogLevel.Error, $"Reloading the model for CUDA failed: {ex.Message}");
                FileManager.CurrentlyLoadingModel = false;
                return "cpu";
            }
            finally
            {
                foreach (var kv in saved) Dictionary.toggleState[kv.Key] = kv.Value;
            }

            // The model loads in the background; it clears CurrentlyLoadingModel when done
            for (int i = 0; i < waitSteps && FileManager.CurrentlyLoadingModel; i++) await Task.Delay(100);
            UpdateStatus();
            if (FileManager.CurrentlyLoadingModel) return "loading";
            return AIManager.ExecutionProvider switch { "CUDA" or "TensorRT" => "cuda", "CPU" => "cpu", _ => "failed" };
        }

        private bool _restartingWhales;

        /// <summary>
        /// "Restart Whales" after the CUDA or TensorRT setup. An update kept for later is installed on the way (its
        /// script starts Whales again). Otherwise a new Whales starts now, and the install as this one closes is
        /// skipped: it would copy files over the Whales that's starting.
        /// </summary>
        private void RestartWhales() => _ = RestartWhalesAsync();

        private async Task RestartWhalesAsync()
        {
            if (_restartingWhales || UpdateManager.InstallScriptStarted) return;   // already restarting, or an update restarts it
            _restartingWhales = true;
            try
            {
                if (_stagedUpdate != null && !_updateInstalling && !_updateStaging && await InstallStagedUpdateNowAsync(quiet: true)) return;

                string? exe = Environment.ProcessPath;
                if (exe != null)
                {
                    Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory });
                    _exitInstallTried = true;
                    _stageCts?.Cancel();   // a download for later that's still running keeps nothing
                }
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                _restartingWhales = false;
                MessageBox.Show($"Couldn't restart Whales: {ex.Message}. Close it and open it again.", "Whales");
            }
        }

        private void ShowCudaDone(string title, string text)
        {
            SetCudaBadge("✓", CudaBadge.Done);
            Cuda.Title = title;
            Cuda.Text = text;
            SetCudaBar(1);
            Cuda.Footer = "";
            var buttons = new List<(string, bool, Action)> { ("Close", true, CloseCudaOverlay) };
            if (LegacyCudaButton(() => ShowCudaDone(title, text)) is { } remove) buttons.Add(remove);
            SetCudaButtons(buttons.ToArray());
        }

        private void ShowCudaError(string title, string text, Action? retry = null, string retryLabel = "Try again")
        {
            SetCudaBadge("!", CudaBadge.Warning);
            Cuda.Title = title;
            Cuda.Text = text;
            SetCudaBar(null);
            Cuda.Footer = "";
            var buttons = new List<(string, bool, Action)>();
            if (retry != null) buttons.Add((retryLabel, true, retry));
            buttons.Add(("Close", retry == null, CloseCudaOverlay));
            SetCudaButtons(buttons.ToArray());
        }

        private static string TimeLeft(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return "";
            if (seconds < 60) return "under a minute left";
            if (seconds < 3600) return $"about {Math.Ceiling(seconds / 60)} min left";
            return $"about {seconds / 3600:0.0} h left";
        }

        private static string ShortDir(string dir)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (dir.StartsWith(local, StringComparison.OrdinalIgnoreCase)) return "%LOCALAPPDATA%" + dir[local.Length..];
            if (dir.StartsWith(pf, StringComparison.OrdinalIgnoreCase)) return "Program Files" + dir[pf.Length..];
            return dir;
        }

        private static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        #endregion

        #region Overlay (the shared StepOverlay card)

        private void CloseCudaOverlay()
        {
            if (!Cuda.IsOpen) return;
            if (_cudaSetupRunning) { Cuda.Hide(); return; }   // keeps running hidden
            Cuda.Close();
        }

        private void SetCudaBadge(string center, CudaBadge mode) => Cuda.SetBadge(center, mode);
        private void SetCudaOverall(double fraction) => Cuda.SetOverall(fraction);
        private void SetCudaBar(double? fraction) => Cuda.SetBar(fraction);
        private void SetCudaNote(string text, Color? color) => Cuda.SetNote(text, color);
        private void SetCudaButtons(params (string label, bool primary, Action click)[] buttons) => Cuda.SetButtons(buttons);
        private void ClearCudaRows() => Cuda.ClearRows();
        private void AddCudaRow(string key, string label, string status, RowState state) => Cuda.AddRow(key, label, status, state);
        private void SetCudaRow(string key, RowState state, string? status) => Cuda.SetRow(key, state, status);

        #endregion
    }
}
