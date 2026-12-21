using Whales2.AILogic;
using Whales2.Class;
using Whales2.Other;
using Other;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using UILibrary;
using IOPath = System.IO.Path;
using LogLevel = Other.LogManager.LogLevel;

namespace Whales2
{
    /// <summary>
    /// The Performance page's "Graphics card" and "Engine" rows, and the Engine chip's tooltip with the GPU readout. The card
    /// and the engine are this PC's choices (EngineSettings, not part of configs); changing one reloads the model.
    /// </summary>
    public partial class MainWindow
    {
        private ADropdown? _gpuDropdown, _engineDropdown;
        private ComboBoxItem? _engineCudaItem, _engineTrtItem;
        private Whales2.UILibrary.APButton? _trtSetupButton;
        private bool _engineRowsUpdating;
        private string _gpuListSignature = "";
        private TextBlock? _engineTipText;
        private string? _gpuRowNote;

        private static string AutomaticGpuLabel => AppInfo.IsDirectML ? "Automatic (high performance)" : "Automatic (fastest card)";

        #region Graphics card

        private ADropdown BuildGraphicsCardRow()
        {
            // An empty key: the choice is saved in EngineSettings, never in the settings that configs are made from
            _gpuDropdown = new ADropdown("Graphics card", "", "Which graphics card runs the model");
            FillGraphicsCards(null);
            _gpuDropdown.DropdownBox.SelectionChanged += GraphicsCard_SelectionChanged;
            _gpuDropdown.DropdownBox.DropDownOpened += (_, _) =>
            {
                // DXGI lists quickly and sees a card plugged in since; the CUDA list is read once per run
                if (AppInfo.IsDirectML) FillGraphicsCards(ListGraphicsCards());
            };
            _ = RefreshGraphicsCardsAsync();
            return _gpuDropdown;
        }

        private async Task RefreshGraphicsCardsAsync()
        {
            try
            {
                var cards = await Task.Run(ListGraphicsCards);
                FillGraphicsCards(cards);
                RefreshEngineRow();   // the TensorRT row can check the cards' files now that they're listed
            }
            catch (Exception ex)
            {
                LogManager.Log(LogLevel.Warning, $"Couldn't list the graphics cards: {ex.Message}");
            }
        }

        /// <summary>(key, label) of every card the model can run on in this build. Runs off the UI thread (cuInit can be slow).</summary>
        private static List<(string Key, string Label)> ListGraphicsCards()
        {
            var list = new List<(string, string)>();
            if (AppInfo.IsDirectML)
            {
                var adapters = DirectMLAdapter.List();
                var keys = DirectMLAdapter.Keys(adapters);
                for (int i = 0; i < adapters.Count; i++)
                    list.Add((keys[i], CardLabel(adapters[i].Name, adapters[i].DedicatedMemory, keys[i])));
            }
            else
            {
                var devices = CudaDevices.List(out string? error);
                if (error != null) LogManager.Log(LogLevel.Info, $"CUDA devices: {error}");
                var keys = CudaDevices.Keys(devices);
                for (int i = 0; i < devices.Count; i++)
                    list.Add((keys[i], CardLabel(devices[i].Name, devices[i].TotalMemory, keys[i])));
            }
            return list;
        }

        private static string CardLabel(string name, ulong memory, string key)
        {
            GpuKey.TryParse(key, out _, out _, out int occurrence);
            return name + (occurrence > 1 ? $" #{occurrence}" : "") + (memory > 0 ? $" · {GpuKey.FormatMemory(memory)}" : "");
        }

        /// <summary>Automatic plus each card; selects the saved one. A saved card that isn't there now stays listed, marked.</summary>
        private void FillGraphicsCards(IReadOnlyList<(string Key, string Label)>? cards)
        {
            if (_gpuDropdown == null) return;
            string? saved = EngineSettings.GpuKey;
            string signature = string.Join("\n", cards?.Select(c => c.Key) ?? new[] { "(pending)" }) + "\n" + saved;
            if (signature == _gpuListSignature) return;
            _gpuListSignature = signature;

            _engineRowsUpdating = true;
            try
            {
                var box = _gpuDropdown.DropdownBox;
                box.Items.Clear();
                box.Items.Add(EngineItem(AutomaticGpuLabel, null));
                int select = 0;
                _gpuRowNote = null;
                foreach (var (key, label) in cards ?? Array.Empty<(string, string)>())
                {
                    box.Items.Add(EngineItem(label, key));
                    if (key == saved) select = box.Items.Count - 1;
                }
                if (saved != null && select == 0)
                {
                    string name = GpuKey.NameOf(saved) ?? "Chosen card";
                    // Still listing (shown as chosen), or gone (unplugged eGPU, moved card): automatic is used until it's back
                    bool missing = cards != null;
                    box.Items.Add(EngineItem(missing ? $"{name} (not found)" : name, saved));
                    select = box.Items.Count - 1;
                    if (missing) _gpuRowNote = $"{name} isn't connected, so the {(AppInfo.IsDirectML ? "high-performance" : "fastest")} card is used until it's back";
                }
                box.SelectedIndex = select;
                UpdateGraphicsCardDescription();
            }
            finally
            {
                _engineRowsUpdating = false;
            }
        }

        private ComboBoxItem EngineItem(string label, string? tag) => new()
        {
            Content = label,
            Tag = tag,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0, 0, 0)),
            FontFamily = TryFindResource("UIFont") as FontFamily
        };

        private async void GraphicsCard_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_engineRowsUpdating || _suppressDropdownSideEffects) return;
            if (e.AddedItems.Count == 0 || e.AddedItems[0] is not ComboBoxItem item) return;
            string? key = item.Tag as string;
            if (key == EngineSettings.GpuKey) return;

            if (!CanChangeEngineNow())
            {
                RevertSelection(_gpuDropdown!, e);
                return;
            }

            EngineSettings.GpuKey = key;
            _gpuListSignature = "";
            UpdateGraphicsCardDescription();
            await ReloadModelForEngineAsync(key == null ? "Graphics card set to automatic" : $"Graphics card set to {GpuKey.NameOf(key)}");
        }

        private void UpdateGraphicsCardDescription()
        {
            if (_gpuDropdown == null) return;
            string text = _gpuRowNote
                ?? (FileManager.AIManager?.IsRunning == true && AIManager.GpuName is { } running ? $"The model runs on {running}" : "Which graphics card runs the model");
            if (_gpuDropdown.RowDescription.Text != text)
                Whales2.UILibrary.RowText.SetDescription(_gpuDropdown.RowDescription, text);
        }

        #endregion

        #region Engine (CUDA build)

        private ADropdown BuildEngineRow()
        {
            _engineDropdown = new ADropdown("Engine", "",
                "TensorRT is often faster on NVIDIA cards. The first time a model loads with it, it's optimized for your card, which takes a few minutes");
            _engineCudaItem = EngineItem("CUDA", EngineSettings.EngineCuda);
            _engineTrtItem = EngineItem("TensorRT (FP16)", EngineSettings.EngineTensorRt);
            _engineDropdown.DropdownBox.Items.Add(_engineCudaItem);
            _engineDropdown.DropdownBox.Items.Add(_engineTrtItem);
            RefreshEngineRow();
            _engineDropdown.DropdownBox.SelectionChanged += Engine_SelectionChanged;
            _engineDropdown.DropdownBox.DropDownOpened += (_, _) => RefreshEngineRow();
            return _engineDropdown;
        }

        /// <summary>The TensorRT item says whether it's set up (found in Whales' folder or on PATH); picking it before that opens its setup.</summary>
        internal void RefreshEngineRow()
        {
            if (_engineDropdown == null || _engineTrtItem == null || _engineCudaItem == null || AppInfo.IsDirectML) return;
            var trt = TensorRtSetup.Check();
            _engineRowsUpdating = true;
            try
            {
                _engineTrtItem.Content = trt.Ready ? $"TensorRT {trt.ShortVersionText} (FP16)" : "TensorRT (FP16), set it up first";
                RefreshTrtSetupRow(trt);
                _engineDropdown.DropdownBox.SelectedItem = EngineSettings.UseTensorRt ? _engineTrtItem : _engineCudaItem;
            }
            finally
            {
                _engineRowsUpdating = false;
            }
        }

        /// <summary>The Performance page row that opens the TensorRT screen.</summary>
        private Whales2.UILibrary.APButton BuildTensorRtSetupRow()
        {
            _trtSetupButton = new Whales2.UILibrary.APButton("Set up TensorRT");
            _trtSetupButton.Reader.Click += (_, _) => OpenTensorRtSetup();
            // Not the cards yet: the first CUDA device list starts CUDA, which mustn't hold up the window (the list
            // being read in the background refreshes this row when it's done)
            if (!AppInfo.IsDirectML) RefreshTrtSetupRow(TensorRtSetup.Check(), checkCards: false);
            return _trtSetupButton;
        }

        /// <summary>
        /// "Set up TensorRT" until it's set up; after that the row says so, so it doesn't read as a new download. Whales'
        /// own download can still lack the builder file for a card added since (the TensorRT screen offers it then).
        /// </summary>
        private void RefreshTrtSetupRow(TensorRtCheck trt, bool checkCards = true)
        {
            if (_trtSetupButton == null) return;
            var missing = checkCards && trt.Ready && trt.OwnCopy && trt.FromPackage
                ? TensorRtDownloader.Missing(TrtCardPlan().Files)
                : new List<TensorRtPackageFile>();
            bool done = trt.Ready && missing.Count == 0;
            _trtSetupButton.ButtonTitle.Content = done ? "TensorRT" : "Set up TensorRT";
            Whales2.UILibrary.RowText.SetDescription(_trtSetupButton.RowDescription,
                done ? $"TensorRT {trt.ShortVersionText} is set up{(trt.OwnCopy ? "" : ", found on your PATH")}. Nothing to download again"
                : trt.Ready ? $"TensorRT {trt.ShortVersionText} is set up, but your graphics card needs " +
                              $"{(missing.Count == 1 ? "one more file" : $"{missing.Count} more files")} (about {CudaSetup.Mb(missing.Sum(f => f.AssetSize))})"
                : "Often faster on NVIDIA cards. Whales downloads it and sets it up");
        }

        private async void Engine_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_engineRowsUpdating || _suppressDropdownSideEffects) return;
            if (e.AddedItems.Count == 0 || e.AddedItems[0] is not ComboBoxItem { Tag: string engine }) return;
            if (engine == EngineSettings.Engine) return;

            if (engine == EngineSettings.EngineTensorRt && !TensorRtSetup.Check().Ready)
            {
                RevertSelection(_engineDropdown!, e);
                OpenTensorRtSetup();
                return;
            }

            if (!CanChangeEngineNow())
            {
                RevertSelection(_engineDropdown!, e);
                return;
            }

            EngineSettings.Engine = engine;
            await ReloadModelForEngineAsync(engine == EngineSettings.EngineTensorRt
                ? "Engine set to TensorRT (FP16). Each model's first load with it takes a few minutes"
                : "Engine set to CUDA");
        }

        /// <summary>Switches to TensorRT from the setup screen (enables the row first).</summary>
        internal async Task UseTensorRtAsync()
        {
            if (!CanChangeEngineNow()) return;
            EngineSettings.Engine = EngineSettings.EngineTensorRt;
            RefreshEngineRow();
            await ReloadModelForEngineAsync("Engine set to TensorRT (FP16). The first load optimizes the model, which takes a few minutes");
        }

        #endregion

        #region Reloading

        /// <summary>Not while a model loads (a TensorRT engine build can't be stopped halfway) or a benchmark runs.</summary>
        private bool CanChangeEngineNow()
        {
            if (_benchmarkRunning)
            {
                LogManager.Log(LogLevel.Warning, "Wait for the benchmark to finish (or cancel it) first.", true, 4000);
                return false;
            }
            if (FileManager.CurrentlyLoadingModel && HasModel)
            {
                LogManager.Log(LogLevel.Warning, "Wait until the model has finished loading, then change it.", true, 4000);
                return false;
            }
            return true;
        }

        private void RevertSelection(ADropdown dropdown, SelectionChangedEventArgs e)
        {
            _engineRowsUpdating = true;
            try
            {
                dropdown.DropdownBox.SelectedItem = e.RemovedItems.Count > 0 ? e.RemovedItems[0] : null;
            }
            finally
            {
                _engineRowsUpdating = false;
            }
        }

        /// <summary>
        /// Loads the current model again so a new card or engine takes effect, the same safe way as the CUDA switch: aiming
        /// paused for a frame, the old model disposed, a new one started (it clears CurrentlyLoadingModel when ready).
        /// </summary>
        private async Task ReloadModelForEngineAsync(string message)
        {
            string model = Dictionary.lastLoadedModel;
            if (FileManager.AIManager == null || !HasModel)
            {
                LogManager.Log(LogLevel.Info, $"{message}. It's used for the next model you load.", true, 3500);
                return;
            }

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
                LogManager.Log(LogLevel.Info, $"{message}. Reloading {IOPath.GetFileNameWithoutExtension(model)}.", true, 3500);
            }
            catch (Exception ex)
            {
                LogManager.Log(LogLevel.Error, $"Reloading the model failed: {ex.Message}", true, 5000);
                FileManager.CurrentlyLoadingModel = false;
            }
            finally
            {
                foreach (var kv in saved) Dictionary.toggleState[kv.Key] = kv.Value;
            }
            UpdateStatus();
        }

        #endregion

        #region Engine chip readout

        /// <summary>The Engine chip's tooltip: engine, card and the live GPU readout. Starts the GPU monitor.</summary>
        private void SetUpEngineChipTooltip()
        {
            _engineTipText = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 360 };
            var tip = new ToolTip { Content = _engineTipText };
            tip.Opened += (_, _) =>
            {
                GpuMonitor.Demand();
                UpdateEngineChipTooltip();
            };
            EngineChip.ToolTip = tip;
            ToolTipService.SetShowDuration(EngineChip, 60_000);

            GpuMonitor.Target = CurrentGpuTarget;
            GpuMonitor.KeepPolling = () => FileManager.AIManager?.IsRunning == true;
            GpuMonitor.Start();
        }

        /// <summary>The card the model runs on, else the one it would run on (called on the monitor's thread).</summary>
        private static GpuTarget? CurrentGpuTarget()
        {
            if (FileManager.AIManager?.IsRunning == true && AIManager.ActiveGpu is { } active) return active;
            if (AppInfo.IsDirectML)
                return DirectMLAdapter.Pick(EngineSettings.GpuKey).Adapter is { } adapter ? GpuTarget.From(adapter) : null;
            var (_, device) = CudaDevices.Resolve(EngineSettings.GpuKey);
            return device != null ? GpuTarget.From(device) : null;
        }

        /// <summary>Called by UpdateStatus: refreshes the tooltip text (live while it's open) and the card row's note.</summary>
        private void UpdateEngineChipTooltip()
        {
            UpdateGraphicsCardDescription();
            if (_engineTipText == null) return;
            bool open = EngineChip.ToolTip is ToolTip { IsOpen: true };
            if (open) GpuMonitor.Demand();
            if (!open && _engineTipText.Text.Length > 0) return;
            _engineTipText.Text = EngineSummary();
        }

        private static string SoFar(DateTime startedUtc)
        {
            var elapsed = DateTime.UtcNow - startedUtc;
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
            return $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
        }

        private string EngineSummary()
        {
            var text = new StringBuilder();
            bool running = FileManager.AIManager?.IsRunning == true;
            string engine = running ? AIManager.ExecutionProvider : FileManager.CurrentlyLoadingModel && HasModel ? (AIManager.LoadStage ?? "Loading the model") : "No model running";
            text.Append("Engine: ").Append(engine).Append(AppInfo.IsDirectML ? " (DirectML build)" : "");
            if (running && AIManager.CpuFallbackReason is { } why)
                text.Append("\nThe model runs on the CPU, usually 10 to 40 times slower than on a graphics card. ").Append(why)
                    .Append("\nClick this chip to fix it.");
            if (running && AIManager.GpuName is { } gpu) text.Append("\nGraphics card: ").Append(gpu);
            if (running && AIManager.PartlyOnCpu && AIManager.PartlyOnCpuNote is { } partly) text.Append('\n').Append(partly);
            if (AIManager.EngineNote is { } note) text.Append('\n').Append(note);
            if (FileManager.AIManager?.TensorRtBuildStartedUtc is DateTime started)
                text.Append($" ({SoFar(started)} so far)");
            else if (AIManager.TensorRtBuildingSinceUtc is DateTime other)
                text.Append($"\nTensorRT is still optimizing an earlier model in the background ({SoFar(other)} so far). " +
                            "It can't be stopped halfway, so the graphics card is busier until it's done.");

            if (GpuMonitor.Latest is { } r && (DateTime.UtcNow - r.TimeUtc).TotalSeconds < 5)
            {
                text.Append("\n\n").Append(r.Name);
                var parts = new List<string>();
                if (r.LoadPercent is double load) parts.Add($"load {load:0}%");
                if (r.TemperatureC is double temp) parts.Add($"{temp:0} °C");
                if (r.PowerWatts is double watts) parts.Add($"{watts:0} W");
                if (parts.Count > 0) text.Append('\n').Append(string.Join(" · ", parts));
                if (r.MemoryUsed is ulong used && r.MemoryTotal is ulong total)
                    text.Append($"\nMemory {GpuKey.FormatMemory(used)} of {GpuKey.FormatMemory(total)}");
                if (r.ProcessMemory is ulong own) text.Append($"\nWhales itself uses {GpuKey.FormatMemory(own)}");
            }
            else
            {
                text.Append("\n\nReading the graphics card…");
            }

            text.Append("\n\n").Append(AppInfo.IsDirectML ? "Click for details" : "Click to check the CUDA setup");
            return text.ToString();
        }

        #endregion
    }
}
