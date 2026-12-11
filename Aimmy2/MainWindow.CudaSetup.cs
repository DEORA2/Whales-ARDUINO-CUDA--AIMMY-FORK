using Whales2.AILogic;
using Whales2.Class;
using Whales2.Other;
using Other;
using Visuality;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Ellipse = System.Windows.Shapes.Ellipse;
using Rectangle = System.Windows.Shapes.Rectangle;
using Shape = System.Windows.Shapes.Shape;
using IOPath = System.IO.Path;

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
        private static readonly Color CudaGreen = Color.FromRgb(0x3D, 0xDC, 0x84);
        private static readonly Color CudaAmber = Color.FromRgb(0xFF, 0xB0, 0x3B);
        private static readonly Color CudaRed = Color.FromRgb(0xFF, 0x4D, 0x5E);
        private const double CudaRingSize = 104, CudaRingThickness = 7;

        private CudaCheck? _cudaCheckAtStart;
        private Grid? _cudaOverlay;
        private Border? _cudaCard;
        private bool _cudaSetupRunning;
        private CancellationTokenSource? _cudaCts;
        private double _cudaOverall;

        private TextBlock? _cudaTitle, _cudaText, _cudaCenter, _cudaFooter, _cudaNote;
        private Ellipse? _cudaRing, _cudaComet, _cudaGlow;
        private Grid? _cudaBar;
        private ScaleTransform? _cudaBarScale;
        private Rectangle? _cudaShimmer;
        private StackPanel? _cudaRows, _cudaButtons;
        private readonly Dictionary<string, (Border icon, TextBlock label, TextBlock status)> _cudaRowMap = new();

        private enum RowState { Waiting, Active, Done, Failed, Skipped }

        #region Start-up

        /// <summary>First thing on start, before any model loads: installed-but-not-on-PATH DLLs go on this process's PATH.</summary>
        private void PrepareCudaOnStart()
        {
            try
            {
                var check = CudaSetup.Check();
                _cudaCheckAtStart = check;
                if (check.State == CudaState.NotOnPath)
                    CudaSetup.AddToProcessPath(check.DirsToAdd);
                LogManager.Log(LogManager.LogLevel.Info,
                    $"CUDA check: {check.State}, driver {check.DriverVersion ?? "none"}" +
                    (check.Missing.Count > 0 ? $", missing {string.Join(", ", check.Missing)}" : "") +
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
            if (check == null || !Dictionary.toggleState.TryGetValue(CudaToggleKey, out var on) || on != true) return;
            await Task.Delay(800);   // let the window settle first
            switch (check.State)
            {
                case CudaState.NotOnPath:
                    await RunCudaPathFixAsync(check, autoClose: true);
                    break;
                case CudaState.Missing:
                case CudaState.DriverTooOld:
                case CudaState.NoDriver:
                    ShowCudaOverlay(check, fromStart: true);
                    break;
            }
        }

        /// <summary>Settings → Check CUDA and cuDNN, and a click on the Engine chip.</summary>
        internal void OpenCudaSetup()
        {
            if (_cudaOverlay != null)
            {
                _cudaOverlay.Visibility = Visibility.Visible;   // a setup running in the background: show it again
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

        private void RenderCudaOffer(CudaCheck check)
        {
            var packages = CudaSetup.PackagesFor(check.Missing);
            long download = packages.Sum(p => p.Size);
            long need = CudaSetup.SpaceStillNeeded(packages), free = CudaSetup.FreeSpace();
            string drive = IOPath.GetPathRoot(CudaSetup.InstallRoot)?.TrimEnd('\\') ?? "C:";

            BuildCudaOverlay();
            SetCudaBadge("CUDA", CudaBadge.Info);
            _cudaTitle!.Text = "Set up CUDA for your GPU";
            _cudaText!.Text =
                "Whales runs the AI model on your NVIDIA GPU with CUDA 12 and cuDNN 9. " +
                (check.Found.Count > 0 ? "Some of their files aren't on this PC" : "They aren't on this PC") +
                ", so the model runs on the CPU, which is much slower.\n\n" +
                $"Whales can set them up for you now: it downloads NVIDIA's files (about {CudaSetup.Mb(download)}), checks them against NVIDIA's checksums " +
                "and adds them to your PATH. No installer windows and no admin rights needed.";
            ClearCudaRows();
            foreach (var p in packages) AddCudaRow(p.Key, p.Label, CudaSetup.Mb(p.Size), RowState.Waiting);
            AddCudaRow("path", "Add to your PATH", "", RowState.Waiting);
            AddCudaRow("gpu", "Check your GPU", "", RowState.Waiting);
            SetCudaNote($"Goes in {CudaSetup.InstallRoot}. Needs about {CudaSetup.Mb(need)} free on {drive} ({CudaSetup.Mb(free)} free). " +
                        "These are NVIDIA's files under NVIDIA's licence (CUDA Toolkit EULA, cuDNN licence); setting them up means you accept it.",
                        free < need ? CudaAmber : (Color?)null);
            SetCudaBar(null);
            _cudaFooter!.Text = "";
            SetCudaButtons(
                ("Set up now", true, () => _ = RunCudaInstallAsync(check, packages)),
                ("Not now", false, CloseCudaOverlay),
                ("Don't ask again", false, () =>
                {
                    TurnOffCudaOnStart();
                    CloseCudaOverlay();
                    new NoticeBar("Turn \"Set up CUDA on start\" back on in Settings any time.", 4000).Show();
                }));
        }

        private void RenderCudaDriver(CudaCheck check)
        {
            BuildCudaOverlay();
            SetCudaBadge("!", CudaBadge.Warning);
            bool tooOld = check.State == CudaState.DriverTooOld;
            _cudaTitle!.Text = tooOld ? "Update your NVIDIA driver" : "Install your NVIDIA driver";
            _cudaText!.Text = tooOld
                ? $"CUDA 12 needs NVIDIA driver {CudaSetup.MinDriver:0.00} or newer, and this PC has {check.DriverVersion}. " +
                  "Whales can't update the driver for you: install the latest one from NVIDIA (or with the NVIDIA App), then restart Whales."
                : "Your NVIDIA GPU's driver isn't installed, so CUDA can't run and the model uses the CPU. " +
                  "Install the driver from NVIDIA (or with the NVIDIA App), then restart Whales.";
            ClearCudaRows();
            SetCudaNote("", null);
            SetCudaBar(null);
            _cudaFooter!.Text = "";
            SetCudaButtons(
                ("Get the driver", true, () => OpenUrl("https://www.nvidia.com/en-us/drivers/")),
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
            BuildCudaOverlay();
            SetCudaBadge("CPU", CudaBadge.Info);
            _cudaTitle!.Text = "No NVIDIA GPU found";
            _cudaText!.Text = "CUDA needs an NVIDIA graphics card, so the model runs on the CPU.";
            ClearCudaRows();
            SetCudaNote("", null);
            SetCudaBar(null);
            _cudaFooter!.Text = "";
            SetCudaButtons(("Close", true, CloseCudaOverlay));
        }

        private void RenderCudaReady(CudaCheck check)
        {
            BuildCudaOverlay();
            SetCudaBadge("✓", CudaBadge.Done);
            _cudaTitle!.Text = "CUDA is set up";
            bool cpu = FileManager.AIManager != null && AIManager.ExecutionProvider == "CPU";
            _cudaText!.Text = $"CUDA 12 and cuDNN 9 are on your PATH, and your NVIDIA driver is {check.DriverVersion}." +
                              (cpu ? "\n\nThe model is still running on the CPU: switch it to CUDA below." : "");
            ClearCudaRows();
            foreach (var group in check.Found.GroupBy(f => IOPath.GetDirectoryName(f.Value) ?? "", StringComparer.OrdinalIgnoreCase))
            {
                bool cudnn = group.Any(f => f.Key.StartsWith("cudnn", StringComparison.OrdinalIgnoreCase));
                bool cuda = group.Any(f => !f.Key.StartsWith("cudnn", StringComparison.OrdinalIgnoreCase));
                string what = cuda && cudnn ? "CUDA 12 and cuDNN 9" : cudnn ? "cuDNN 9" : "CUDA 12";
                AddCudaRow("found:" + group.Key, what, ShortDir(group.Key), RowState.Done);
            }
            SetCudaNote("", null);
            SetCudaBar(null);
            _cudaFooter!.Text = "";
            var buttons = new List<(string, bool, Action)>();
            if (cpu) buttons.Add(("Switch the model to CUDA", true, () => _ = SwitchToCudaFromReadyAsync()));
            buttons.Add(("Close", !cpu, CloseCudaOverlay));
            // Offer Whales' own copy only when it isn't the one already in use
            bool usingOwn = check.Found.Values.All(f => f.StartsWith(CudaSetup.InstallBin, StringComparison.OrdinalIgnoreCase));
            if (!usingOwn) buttons.Add(("Install Whales' own copy", false, () => _ = RunCudaInstallAsync(check, CudaSetup.Packages.ToList())));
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
            BuildCudaOverlay();
            SetCudaBadge("", CudaBadge.Progress);
            _cudaTitle!.Text = "Setting up CUDA";
            _cudaText!.Text = "CUDA 12 and cuDNN 9 are installed, but Windows can't find them because they aren't on your PATH. Adding them.";
            ClearCudaRows();
            foreach (var dir in check.DirsToAdd)
            {
                var dlls = check.Found.Where(f => string.Equals(IOPath.GetDirectoryName(f.Value), dir, StringComparison.OrdinalIgnoreCase)).Select(f => f.Key).ToList();
                bool cudnn = dlls.Any(d => d.StartsWith("cudnn", StringComparison.OrdinalIgnoreCase));
                bool cuda = dlls.Any(d => !d.StartsWith("cudnn", StringComparison.OrdinalIgnoreCase));
                AddCudaRow("found:" + dir, cuda && cudnn ? "Found CUDA 12 and cuDNN 9" : cudnn ? "Found cuDNN 9" : "Found CUDA 12", ShortDir(dir), RowState.Waiting);
            }
            AddCudaRow("path", "Add to your PATH", "", RowState.Waiting);
            SetCudaNote("", null);
            SetCudaBar(0);
            _cudaFooter!.Text = "";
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

            ShowCudaDone("CUDA is ready", "CUDA 12 and cuDNN 9 are on your PATH, so the model runs on your GPU.");
            if (autoClose)
            {
                var shown = _cudaOverlay;
                await Task.Delay(2600);
                if (!_cudaSetupRunning && ReferenceEquals(_cudaOverlay, shown)) CloseCudaOverlay();
            }
        }

        private async Task RunCudaInstallAsync(CudaCheck check, List<CudaPackage> packages)
        {
            if (_cudaSetupRunning) return;
            long need = CudaSetup.SpaceStillNeeded(packages), free = CudaSetup.FreeSpace();
            if (free < need)
            {
                ShowCudaError("Not enough free space",
                    $"Setting up CUDA needs about {CudaSetup.Mb(need)} free on the drive of {CudaSetup.InstallRoot}, and it has {CudaSetup.Mb(free)}. Free some space and try again.",
                    retry: () => _ = RunCudaInstallAsync(check, packages));
                return;
            }

            _cudaSetupRunning = true;
            _cudaCts = new CancellationTokenSource();
            BuildCudaOverlay();
            SetCudaBadge("0%", CudaBadge.Progress);
            _cudaTitle!.Text = "Setting up CUDA";
            _cudaText!.Text = "Downloading NVIDIA's CUDA 12 and cuDNN 9 files. You can keep using Whales: hide this and it carries on. The Engine chip shows how far it is; it or Settings → Check CUDA and cuDNN brings this back.";
            ClearCudaRows();
            foreach (var p in packages) AddCudaRow(p.Key, p.Label, CudaSetup.Mb(p.Size), RowState.Waiting);
            AddCudaRow("path", "Add to your PATH", "", RowState.Waiting);
            AddCudaRow("gpu", "Check your GPU", "", RowState.Waiting);
            SetCudaNote("", null);
            SetCudaBar(0);
            _cudaFooter!.Text = "Starting…";
            SetCudaButtons(
                ("Hide", false, () => { if (_cudaOverlay != null) _cudaOverlay.Visibility = Visibility.Collapsed; }),
                ("Cancel", false, () => _cudaCts?.Cancel()));

            string? activeKey = null;
            var progress = new Progress<CudaSetupProgress>(p =>
            {
                activeKey = p.Key;
                foreach (var earlier in packages.TakeWhile(x => x.Key != p.Key))
                    if (_cudaRowMap.TryGetValue(earlier.Key, out var row) && row.status.Text != "Done" && row.status.Text != "Already set up")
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
                    _cudaFooter!.Text = $"{CudaSetup.Mb(p.BytesDone)} of {CudaSetup.Mb(p.BytesTotal)} · {CudaSetup.Mb((long)p.BytesPerSecond)}/s · {TimeLeft(left)}";
                }
                else if (p.Phase is CudaSetupPhase.Checking or CudaSetupPhase.Unpacking)
                    _cudaFooter!.Text = $"{CudaSetup.Mb(p.BytesDone)} of {CudaSetup.Mb(p.BytesTotal)} downloaded";
            });

            try
            {
                await CudaSetup.InstallAsync(packages, progress, _cudaCts.Token);
                SetCudaButtons(("Hide", false, () => { if (_cudaOverlay != null) _cudaOverlay.Visibility = Visibility.Collapsed; }));

                activeKey = "path";
                SetCudaRow("path", RowState.Active, "Saving for your user account…");
                var dirs = new List<string> { CudaSetup.InstallBin };
                dirs.AddRange(check.DirsToAdd);
                CudaSetup.AddToProcessPath(dirs);
                var added = await Task.Run(() => CudaSetup.AddToUserPath(dirs));
                SetCudaRow("path", RowState.Done, added.Count > 0 ? "Added for your user account" : "Already there");

                activeKey = "gpu";
                SetCudaRow("gpu", RowState.Active, "Loading the DLLs…");
                _cudaFooter!.Text = "";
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
                    ShowCudaError("CUDA doesn't work yet", problem);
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
                if (_cudaOverlay != null && _cudaOverlay.Visibility != Visibility.Visible)
                    _cudaOverlay.Visibility = Visibility.Visible;   // show the result even if it was hidden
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
                    if (usingOwn)
                        ShowCudaError("The model still runs on the CPU", "CUDA is set up, but ONNX Runtime couldn't use it." + why);
                    else
                        ShowCudaError("The model still runs on the CPU",
                            "ONNX Runtime couldn't use the CUDA files on this PC. Whales' own copy (about 1.4 GB) is known to work." + why,
                            retryLabel: "Install Whales' own copy", retry: () => _ = RunCudaInstallAsync(CudaSetup.Check(), CudaSetup.Packages.ToList()));
                    break;
            }
        }

        private async Task<string> SwitchModelToCudaAsync()
        {
            string model = Dictionary.lastLoadedModel;
            if (FileManager.AIManager == null || string.IsNullOrEmpty(model) || model == "N/A") return "nomodel";

            for (int i = 0; i < 300 && FileManager.CurrentlyLoadingModel; i++) await Task.Delay(100);
            if (FileManager.CurrentlyLoadingModel) return "loading";   // never tear down a model that's still loading
            if (AIManager.ExecutionProvider == "CUDA") return "cuda";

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
            for (int i = 0; i < 600 && FileManager.CurrentlyLoadingModel; i++) await Task.Delay(100);
            UpdateStatus();
            if (FileManager.CurrentlyLoadingModel) return "loading";
            return AIManager.ExecutionProvider switch { "CUDA" => "cuda", "CPU" => "cpu", _ => "failed" };
        }

        private static void RestartWhales()
        {
            try
            {
                string? exe = Environment.ProcessPath;
                if (exe != null) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory });
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Couldn't restart Whales: {ex.Message}. Close it and open it again.", "Whales");
            }
        }

        private void ShowCudaDone(string title, string text)
        {
            SetCudaBadge("✓", CudaBadge.Done);
            _cudaTitle!.Text = title;
            _cudaText!.Text = text;
            SetCudaBar(1);
            _cudaFooter!.Text = "";
            SetCudaButtons(("Close", true, CloseCudaOverlay));
        }

        private void ShowCudaError(string title, string text, Action? retry = null, string retryLabel = "Try again")
        {
            SetCudaBadge("!", CudaBadge.Warning);
            _cudaTitle!.Text = title;
            _cudaText!.Text = text;
            SetCudaBar(null);
            _cudaFooter!.Text = "";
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

        #region Overlay

        private enum CudaBadge { Info, Progress, Done, Warning }

        private void BuildCudaOverlay()
        {
            if (_cudaOverlay != null)
            {
                _cudaOverlay.Visibility = Visibility.Visible;
                return;
            }

            var accent = (Brush)FindResource("ThemeColor");

            // Badge: glow, track, progress ring, rotating comet, text in the middle
            var badge = new Grid { Width = 150, Height = 150, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 6) };
            var themeColor = (FindResource("ThemeColor") as SolidColorBrush)?.Color ?? Colors.Crimson;
            _cudaGlow = new Ellipse
            {
                Width = 150, Height = 150, Opacity = 0.35,
                Fill = new RadialGradientBrush(Color.FromArgb(0x80, themeColor.R, themeColor.G, themeColor.B), Colors.Transparent)
            };
            badge.Children.Add(_cudaGlow);
            badge.Children.Add(new Ellipse { Width = CudaRingSize, Height = CudaRingSize, Stroke = Res<Brush>("UI.Box"), StrokeThickness = CudaRingThickness });
            _cudaRing = new Ellipse
            {
                Width = CudaRingSize, Height = CudaRingSize, StrokeThickness = CudaRingThickness, Stroke = accent,
                StrokeDashCap = PenLineCap.Round, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(-90)
            };
            badge.Children.Add(_cudaRing);
            _cudaComet = new Ellipse
            {
                Width = CudaRingSize + 22, Height = CudaRingSize + 22, StrokeThickness = 3, Stroke = accent, Opacity = 0,
                StrokeDashArray = new DoubleCollection { 5, 200 }, StrokeDashCap = PenLineCap.Round,
                RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(0),
                Effect = new DropShadowEffect { Color = themeColor, BlurRadius = 10, ShadowDepth = 0, Opacity = 0.9 }
            };
            badge.Children.Add(_cudaComet);
            _cudaCenter = new TextBlock
            {
                FontFamily = Res<FontFamily>("UIHeadFont"), FontSize = 26, FontWeight = FontWeights.Bold, Foreground = Res<Brush>("UI.Text"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, 1)
            };
            badge.Children.Add(_cudaCenter);

            _cudaTitle = new TextBlock
            {
                FontFamily = Res<FontFamily>("UIHeadFont"), FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Res<Brush>("UI.Text"),
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
            };
            _cudaText = MakeSmall("", 13);
            _cudaText.TextWrapping = TextWrapping.Wrap;
            _cudaText.TextAlignment = TextAlignment.Center;
            _cudaText.Margin = new Thickness(6, 0, 6, 14);

            _cudaRows = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
            var rowsBox = new Border
            {
                Background = Res<Brush>("UI.KeyBg"), BorderBrush = Res<Brush>("UI.Box"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 8, 14, 8), Child = _cudaRows, Margin = new Thickness(0, 0, 0, 12)
            };

            // Overall bar with a moving shimmer
            _cudaBarScale = new ScaleTransform(0, 1);
            var fill = new Rectangle { Fill = accent, RadiusX = 3, RadiusY = 3, RenderTransform = _cudaBarScale };
            _cudaShimmer = new Rectangle
            {
                Width = 90, HorizontalAlignment = HorizontalAlignment.Left, RenderTransform = new TranslateTransform(-90, 0),
                Fill = new LinearGradientBrush(new GradientStopCollection
                {
                    new(Color.FromArgb(0, 255, 255, 255), 0), new(Color.FromArgb(0x55, 255, 255, 255), 0.5), new(Color.FromArgb(0, 255, 255, 255), 1)
                }, 0)
            };
            _cudaBar = new Grid { Height = 6, ClipToBounds = true, Margin = new Thickness(2, 0, 2, 10) };
            _cudaBar.Children.Add(new Border { Background = Res<Brush>("UI.Box"), CornerRadius = new CornerRadius(3) });
            _cudaBar.Children.Add(fill);
            _cudaBar.Children.Add(_cudaShimmer);

            _cudaNote = MakeSmall("", 11.5);
            _cudaNote.TextWrapping = TextWrapping.Wrap;
            _cudaNote.Margin = new Thickness(2, 0, 2, 12);

            _cudaFooter = MakeSmall("", 12);
            _cudaFooter.VerticalAlignment = VerticalAlignment.Center;
            _cudaFooter.TextTrimming = TextTrimming.CharacterEllipsis;
            _cudaButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var footer = new Grid();
            footer.ColumnDefinitions.Add(new ColumnDefinition());
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footer.Children.Add(_cudaFooter);
            Grid.SetColumn(_cudaButtons, 1);
            footer.Children.Add(_cudaButtons);

            var stack = new StackPanel();
            stack.Children.Add(badge);
            stack.Children.Add(_cudaTitle);
            stack.Children.Add(_cudaText);
            stack.Children.Add(rowsBox);
            stack.Children.Add(_cudaBar);
            stack.Children.Add(_cudaNote);
            stack.Children.Add(footer);

            _cudaCard = new Border
            {
                Width = 600, MaxHeight = 760, Background = Res<Brush>("UI.CardBg"), BorderBrush = Res<Brush>("UI.CardBorder"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(16), Padding = new Thickness(28, 18, 28, 22),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = stack },
                Effect = new DropShadowEffect { BlurRadius = 40, ShadowDepth = 0, Opacity = 0.6, Color = Colors.Black },
                RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(0.96, 0.96)
            };

            _cudaOverlay = new Grid { Margin = new Thickness(8), Opacity = 0 };
            _cudaOverlay.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(0xC0, 0x05, 0x07, 0x08)), CornerRadius = new CornerRadius(14) });
            _cudaOverlay.Children.Add(_cudaCard);
            ((Grid)Content).Children.Add(_cudaOverlay);

            // Fade and scale in
            _cudaOverlay.BeginAnimation(OpacityProperty, Fps30(new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))));
            var pop = Fps30(new DoubleAnimation(0.96, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut } });
            ((ScaleTransform)_cudaCard.RenderTransform).BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            ((ScaleTransform)_cudaCard.RenderTransform).BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        }

        private void CloseCudaOverlay()
        {
            var overlay = _cudaOverlay;
            if (overlay == null) return;
            if (_cudaSetupRunning) { overlay.Visibility = Visibility.Collapsed; return; }   // keeps running hidden
            _cudaOverlay = null;
            _cudaRowMap.Clear();
            var fade = Fps30(new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180)));
            fade.Completed += (_, _) => ((Grid)Content).Children.Remove(overlay);
            overlay.BeginAnimation(OpacityProperty, fade);
        }

        private static T Fps30<T>(T timeline) where T : Timeline
        {
            Timeline.SetDesiredFrameRate(timeline, 30);
            return timeline;
        }

        private void SetCudaBadge(string center, CudaBadge mode)
        {
            if (_cudaRing == null || _cudaCenter == null || _cudaComet == null || _cudaGlow == null) return;
            var color = mode switch { CudaBadge.Done => CudaGreen, CudaBadge.Warning => CudaAmber, _ => (Color?)null };

            if (color is Color c)
            {
                _cudaRing.Stroke = new SolidColorBrush(c);
                _cudaCenter.Foreground = new SolidColorBrush(c);
            }
            else
            {
                _cudaRing.SetResourceReference(Shape.StrokeProperty, "ThemeColor");
                _cudaCenter.Foreground = mode == CudaBadge.Info ? (Brush)FindResource("ThemeColor") : Res<Brush>("UI.Text");
            }
            _cudaCenter.FontSize = center.Length > 3 ? 20 : 30;
            if (_cudaCenter.Text != center)
            {
                _cudaCenter.Text = center;
                if (mode != CudaBadge.Progress) PopCudaCenter();
            }

            // Progress: an animated ring and a spinning comet; otherwise a full, still ring
            var rotate = (RotateTransform)_cudaComet.RenderTransform;
            if (mode == CudaBadge.Progress)
            {
                _cudaComet.Opacity = 1;
                rotate.BeginAnimation(RotateTransform.AngleProperty, Fps30(new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.6)) { RepeatBehavior = RepeatBehavior.Forever }));
                _cudaGlow.BeginAnimation(OpacityProperty, Fps30(new DoubleAnimation(0.2, 0.55, TimeSpan.FromSeconds(1.2))
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } }));
                SetCudaRing(_cudaOverall);
            }
            else
            {
                rotate.BeginAnimation(RotateTransform.AngleProperty, null);
                _cudaComet.Opacity = 0;
                _cudaGlow.BeginAnimation(OpacityProperty, null);
                _cudaGlow.Opacity = mode == CudaBadge.Done ? 0.45 : 0.3;
                SetCudaRing(1);
            }
            if (color is Color glow) _cudaGlow.Fill = new RadialGradientBrush(Color.FromArgb(0x80, glow.R, glow.G, glow.B), Colors.Transparent);
            else if ((FindResource("ThemeColor") as SolidColorBrush)?.Color is Color t) _cudaGlow.Fill = new RadialGradientBrush(Color.FromArgb(0x80, t.R, t.G, t.B), Colors.Transparent);
        }

        private void PopCudaCenter()
        {
            if (_cudaCenter?.RenderTransform is not ScaleTransform scale) return;
            var pop = Fps30(new DoubleAnimation(0.5, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = new BackEase { Amplitude = 0.6, EasingMode = EasingMode.EaseOut } });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        }

        /// <summary>The ring shows a fraction (0..1), easing to it.</summary>
        private void SetCudaRing(double fraction)
        {
            if (_cudaRing == null) return;
            double c = Math.PI * (CudaRingSize - CudaRingThickness) / CudaRingThickness;
            if (_cudaRing.StrokeDashArray == null || _cudaRing.StrokeDashArray.Count != 2 || Math.Abs(_cudaRing.StrokeDashArray[0] - c) > 0.001)
                _cudaRing.StrokeDashArray = new DoubleCollection { c, c * 2 };
            double to = c * (1 - Math.Clamp(fraction, 0, 1));
            _cudaRing.BeginAnimation(Shape.StrokeDashOffsetProperty,
                Fps30(new DoubleAnimation(to, TimeSpan.FromMilliseconds(350)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } }));
        }

        private void SetCudaOverall(double fraction)
        {
            _cudaOverall = Math.Clamp(fraction, 0, 1);
            SetCudaRing(_cudaOverall);
            if (_cudaCenter != null && _cudaComet?.Opacity > 0) _cudaCenter.Text = $"{Math.Floor(_cudaOverall * 100)}%";
            SetCudaBar(_cudaOverall);
        }

        /// <summary>Shows the bar at a fraction, or hides it (null).</summary>
        private void SetCudaBar(double? fraction)
        {
            if (_cudaBar == null || _cudaBarScale == null || _cudaShimmer == null) return;
            _cudaBar.Visibility = fraction == null ? Visibility.Collapsed : Visibility.Visible;
            var shimmer = (TranslateTransform)_cudaShimmer.RenderTransform;
            if (fraction == null || fraction >= 1)
            {
                shimmer.BeginAnimation(TranslateTransform.XProperty, null);
                _cudaShimmer.Opacity = 0;
            }
            else if (_cudaShimmer.Opacity == 0 || shimmer.HasAnimatedProperties == false)
            {
                _cudaShimmer.Opacity = 1;
                shimmer.BeginAnimation(TranslateTransform.XProperty, Fps30(new DoubleAnimation(-90, 560, TimeSpan.FromSeconds(1.8)) { RepeatBehavior = RepeatBehavior.Forever }));
            }
            if (fraction is double f)
                _cudaBarScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                    Fps30(new DoubleAnimation(Math.Clamp(f, 0, 1), TimeSpan.FromMilliseconds(350)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } }));
        }

        private void SetCudaNote(string text, Color? color)
        {
            if (_cudaNote == null) return;
            _cudaNote.Text = text;
            _cudaNote.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
            if (color is Color c) _cudaNote.Foreground = new SolidColorBrush(c);
            else _cudaNote.ClearValue(TextBlock.ForegroundProperty);
        }

        private void SetCudaButtons(params (string label, bool primary, Action click)[] buttons)
        {
            if (_cudaButtons == null) return;
            _cudaButtons.Children.Clear();
            foreach (var (label, primary, click) in buttons)
            {
                var b = MakeButton(label, click, primary);
                b.Margin = new Thickness(8, 0, 0, 0);
                _cudaButtons.Children.Add(b);
            }
        }

        private void ClearCudaRows()
        {
            _cudaRows?.Children.Clear();
            _cudaRowMap.Clear();
        }

        private void AddCudaRow(string key, string label, string status, RowState state)
        {
            if (_cudaRows == null) return;
            var grid = new Grid { Margin = new Thickness(0, 5, 0, 5) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());

            var icon = new Border { Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
            grid.Children.Add(icon);
            var name = new TextBlock
            {
                Text = label, FontFamily = Res<FontFamily>("UIFont"), FontSize = 13.5, FontWeight = FontWeights.Medium,
                Foreground = Res<Brush>("UI.Text"), VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(name, 1);
            grid.Children.Add(name);
            var detail = MakeSmall(status, 12);
            detail.VerticalAlignment = VerticalAlignment.Center;
            detail.HorizontalAlignment = HorizontalAlignment.Right;
            detail.TextTrimming = TextTrimming.CharacterEllipsis;
            detail.Margin = new Thickness(16, 0, 0, 0);
            Grid.SetColumn(detail, 2);
            grid.Children.Add(detail);

            _cudaRows.Children.Add(grid);
            _cudaRowMap[key] = (icon, name, detail);
            SetCudaRow(key, state, null);

            // Slide new rows in
            grid.RenderTransform = new TranslateTransform(0, 6);
            grid.BeginAnimation(OpacityProperty, Fps30(new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240))));
            grid.RenderTransform.BeginAnimation(TranslateTransform.YProperty, Fps30(new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(240))));
        }

        private void SetCudaRow(string key, RowState state, string? status)
        {
            if (!_cudaRowMap.TryGetValue(key, out var row)) return;
            if (status != null) row.status.Text = status;
            row.label.Opacity = state is RowState.Waiting or RowState.Skipped ? 0.6 : 1;

            // Only rebuild the icon when the state changes (keeps the spinner turning smoothly)
            if (row.icon.Tag is RowState current && current == state) return;
            row.icon.Tag = state;
            row.icon.Child = state switch
            {
                RowState.Active => Spinner(),
                RowState.Done => Dot(CudaGreen, "✓"),
                RowState.Failed => Dot(CudaRed, "✕"),
                RowState.Skipped => new TextBlock { Text = "–", Foreground = Res<Brush>("UI.TextDim"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                _ => new Ellipse { Width = 12, Height = 12, Stroke = Res<Brush>("UI.Box"), StrokeThickness = 2 }
            };
            if (state is RowState.Done or RowState.Failed) PopIcon(row.icon);
        }

        private FrameworkElement Spinner()
        {
            var ring = new Ellipse
            {
                Width = 16, Height = 16, StrokeThickness = 2.4, StrokeDashArray = new DoubleCollection { 3.2, 100 }, StrokeDashCap = PenLineCap.Round,
                RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(0)
            };
            ring.SetResourceReference(Shape.StrokeProperty, "ThemeColor");
            ring.RenderTransform.BeginAnimation(RotateTransform.AngleProperty,
                Fps30(new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever }));
            var track = new Grid();
            track.Children.Add(new Ellipse { Width = 16, Height = 16, Stroke = Res<Brush>("UI.Box"), StrokeThickness = 2.4 });
            track.Children.Add(ring);
            return track;
        }

        private static FrameworkElement Dot(Color color, string glyph)
        {
            var grid = new Grid { Width = 18, Height = 18 };
            grid.Children.Add(new Ellipse { Fill = new SolidColorBrush(color) });
            grid.Children.Add(new TextBlock
            {
                Text = glyph, FontSize = 11, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(0x0B, 0x0E, 0x10)),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            });
            return grid;
        }

        private static void PopIcon(FrameworkElement icon)
        {
            icon.RenderTransformOrigin = new Point(0.5, 0.5);
            var scale = new ScaleTransform(0.4, 0.4);
            icon.RenderTransform = scale;
            var pop = Fps30(new DoubleAnimation(0.4, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = new BackEase { Amplitude = 0.7, EasingMode = EasingMode.EaseOut } });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        }

        #endregion
    }
}
