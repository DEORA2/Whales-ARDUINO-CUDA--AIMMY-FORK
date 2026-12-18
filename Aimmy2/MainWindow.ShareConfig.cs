using Newtonsoft.Json;
using Other;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using UILibrary;
using Whales2.Class;
using Whales2.Other;
using Whales2.UILibrary;
using BadgeMode = Whales2.UILibrary.StepOverlay.BadgeMode;

namespace Whales2
{
    /// <summary>
    /// Config share codes (Settings and Home). "Create config share code": pick a config; Whales uploads it to its config
    /// storage (Other/ConfigShareClient.cs) and shows a short code. "Use a config code": Whales gets that config back,
    /// cleans it like a downloaded one, saves it to bin\configs and loads it.
    /// </summary>
    public partial class MainWindow
    {
        private StepOverlay? _shareUi;
        private StepOverlay ShareUi => _shareUi ??= new StepOverlay(this, () => (Panel)Content);
        // The upload or download running now (one at a time); cancelled when the card closes
        private CancellationTokenSource? _shareCts;

        private const string DefaultSharedName = "Shared config";
        private const string CurrentSettingsName = "My settings";
        private const int MaxConfigNameLength = 60;

        /// <summary>Models → Configs → Create config share code, and Home → Config codes.</summary>
        internal void OpenShareConfig() => RenderCreateCode(null);

        /// <summary>Models → Configs → Use a config code.</summary>
        internal void OpenUseConfigCode() => RenderUseCode(ClipboardCode());

        #region Create a code

        private void RenderCreateCode(string? selectPath)
        {
            var ui = ShareUi;
            ui.Show();
            ui.SetBadge("CFG", BadgeMode.Info);
            ui.Title = "Create config share code";
            ui.Text = "Pick a config. Whales uploads it to its config storage at whales.raggy.cc and gives you a short code. " +
                      "Anyone with Whales can enter that code under Use a config code to get the same config. Your mouse " +
                      "device, board, COM port, capture method and display are never uploaded.";
            ui.ClearRows();
            ui.SetBar(null);
            ui.Footer = "";

            var picker = new ADropdown("Config to share", "", "A saved config, or the settings Whales uses right now");
            var box = picker.DropdownBox;
            box.Items.Add(EngineItem("Current settings", null));
            foreach (string path in SavedConfigFiles())
            {
                box.Items.Add(EngineItem(Path.GetFileNameWithoutExtension(path), path));
                if (selectPath != null && string.Equals(path, selectPath, StringComparison.OrdinalIgnoreCase))
                    box.SelectedIndex = box.Items.Count - 1;
            }
            if (box.SelectedIndex < 0) box.SelectedIndex = 0;
            ui.SetExtra(picker);

            ui.SetNote("A code doesn't expire, and anyone who has it can get that config. On/off switches (like sticky aim or " +
                       "predictions) aren't part of configs, so they aren't in it.", null);
            ui.SetButtons(
                ("Create code", true, () => _ = CreateCodeAsync((box.SelectedItem as ComboBoxItem)?.Tag as string)),
                ("Use a config code", false, () => RenderUseCode(ClipboardCode())),
                ("Close", false, CloseShareConfig));
        }

        /// <summary>The .cfg files in bin\configs, by name.</summary>
        private static List<string> SavedConfigFiles()
        {
            try
            {
                string folder = Path.Combine("bin", "configs");
                return Directory.Exists(folder)
                    ? Directory.GetFiles(folder, "*.cfg").OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).ToList()
                    : new List<string>();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new List<string>();
            }
        }

        /// <param name="path">A config file, or null for the current settings.</param>
        private async Task CreateCodeAsync(string? path)
        {
            var ui = ShareUi;
            if (_shareCts != null) return;   // one at a time

            string name;
            ConfigImportResult clean;
            try
            {
                (name, clean) = path == null ? CurrentSettingsForSharing() : ConfigFileForSharing(path);
            }
            catch (Exception ex)
            {
                ui.SetNote($"Couldn't read that config: {ex.Message}", StepOverlay.Amber);
                return;
            }
            if (clean.Error != null)
            {
                ui.SetNote(clean.Error, StepOverlay.Amber);
                return;
            }

            int generation = ui.Generation;
            var cts = _shareCts = new CancellationTokenSource();
            ui.SetBadge("", BadgeMode.Progress);
            ui.SetNote($"Uploading {name}…", null);
            ui.SetButtons(("Cancel", false, CancelShareRequest));

            ShareUploadResult result;
            try
            {
                result = await ConfigShareClient.UploadAsync(name, clean.Json!, cts.Token);
            }
            catch (OperationCanceledException)
            {
                result = new(null, "Stopped. No code was made.");
            }
            catch (Exception ex)
            {
                result = new(null, $"Couldn't upload the config: {ex.Message}");
            }
            finally
            {
                if (_shareCts == cts) _shareCts = null;
                cts.Dispose();
            }

            if (!ui.IsOpen || ui.Generation != generation) return;   // closed meanwhile
            if (result.Code == null)
            {
                RenderCreateCode(path);
                ui.SetNote(result.Error ?? "Whales' config storage didn't make a code.", StepOverlay.Amber);
                return;
            }
            RenderCode(result.Code, name);
        }

        /// <summary>The settings a Save config would write, cleaned like an import.</summary>
        private (string Name, ConfigImportResult Clean) CurrentSettingsForSharing()
        {
            var settings = Dictionary.sliderSettings
                .Concat(Dictionary.dropdownState)
                .GroupBy(kvp => kvp.Key)
                .ToDictionary(g => g.Key, g => (object?)g.First().Value);
            return (CurrentSettingsName, ConfigImport.Sanitize(JsonConvert.SerializeObject(settings), _modelMenu.CurrentImportRules()));
        }

        private (string Name, ConfigImportResult Clean) ConfigFileForSharing(string path)
        {
            var file = new FileInfo(path);
            if (file.Length > DownloadRules.MaxConfigBytes)
                return (file.Name, new ConfigImportResult(null, 0, Array.Empty<string>(), "That config file is too big to be a Whales config."));
            string name = DownloadRules.Clean(Path.GetFileNameWithoutExtension(path), MaxConfigNameLength);
            return (name.Length > 0 ? name : DefaultSharedName,
                    ConfigImport.Sanitize(File.ReadAllText(path), _modelMenu.CurrentImportRules()));
        }

        private void RenderCode(string code, string name)
        {
            var ui = ShareUi;
            ui.SetBadge("✓", BadgeMode.Done);
            ui.Title = "Your config share code";
            ui.Text = $"Anyone with Whales can get \"{name}\" with this code: Models → Use a config code.";
            ui.SetExtra(new TextBox
            {
                Text = code, IsReadOnly = true, FontSize = 34, Padding = new Thickness(10, 8, 10, 8),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                FontFamily = Res<FontFamily>("UIMonoFont"),
                Background = Res<Brush>("UI.KeyBg"), Foreground = Res<Brush>("UI.TextSoft"), BorderBrush = Res<Brush>("UI.Box"),
            });
            ui.SetNote("The code doesn't expire.", null);
            ui.SetButtons(
                ("Copy code", true, () => ui.SetNote(CopyText(code)
                    ? "Copied. Paste it anywhere: a chat, a message, a text file."
                    : "Couldn't use the clipboard: another program has it open. Try again.", null)),
                ("Create another", false, () => RenderCreateCode(null)),
                ("Close", false, CloseShareConfig));
        }

        #endregion

        #region Use a code

        private void RenderUseCode(string prefill)
        {
            var ui = ShareUi;
            ui.Show();
            ui.SetBadge("CFG", BadgeMode.Info);
            ui.Title = "Use a config code";
            ui.Text = "Enter a code someone shared. Whales gets that config from its config storage at whales.raggy.cc, saves " +
                      "it in your configs (bin\\configs) and loads it. Your mouse device, board, COM port, capture method and " +
                      "display don't change.";
            ui.ClearRows();
            ui.SetBar(null);
            ui.Footer = "";

            var box = new TextBox
            {
                Text = prefill, MaxLength = 200, FontSize = 26, Padding = new Thickness(10, 8, 10, 8),
                HorizontalContentAlignment = HorizontalAlignment.Center, CharacterCasing = CharacterCasing.Upper,
                FontFamily = Res<FontFamily>("UIMonoFont"),
                Background = Res<Brush>("UI.KeyBg"), Foreground = Res<Brush>("UI.TextSoft"), BorderBrush = Res<Brush>("UI.Box"),
            };
            ui.SetExtra(box);

            void Check()
            {
                bool typed = box.Text.Trim().Length > 0;
                string? code = ConfigShareClient.FindCode(box.Text);
                ui.SetNote(code != null ? $"Code {code}. Get config loads it."
                    : typed ? "That isn't a config code. A code is 8 letters and digits, like ABCD-EFGH."
                    : "A code looks like ABCD-EFGH.", code == null && typed ? StepOverlay.Amber : null);
            }
            box.TextChanged += (_, _) => Check();
            box.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                _ = UseCodeAsync(box.Text);
            };
            Check();

            ui.SetButtons(
                ("Get config", true, () => _ = UseCodeAsync(box.Text)),
                ("Create a code", false, () => RenderCreateCode(null)),
                ("Close", false, CloseShareConfig));
            // Focus once the box is on screen (before that, Focus does nothing and Enter wouldn't reach it)
            box.Loaded += (_, _) =>
            {
                box.Focus();
                box.CaretIndex = box.Text.Length;
            };
        }

        private async Task UseCodeAsync(string text)
        {
            var ui = ShareUi;
            if (_shareCts != null) return;   // one at a time
            string? code = ConfigShareClient.FindCode(text);
            if (code == null)
            {
                ui.SetNote("That isn't a config code. A code is 8 letters and digits, like ABCD-EFGH.", StepOverlay.Amber);
                return;
            }

            int generation = ui.Generation;
            var cts = _shareCts = new CancellationTokenSource();
            ui.SetBadge("", BadgeMode.Progress);
            ui.SetNote($"Getting the config for {code}…", null);
            ui.SetButtons(("Cancel", false, CancelShareRequest));

            ShareDownloadResult result;
            try
            {
                result = await ConfigShareClient.DownloadAsync(code, cts.Token);
            }
            catch (OperationCanceledException)
            {
                result = new(null, null, "Stopped.");
            }
            catch (Exception ex)
            {
                result = new(null, null, $"Couldn't get the config: {ex.Message}");
            }
            finally
            {
                if (_shareCts == cts) _shareCts = null;
                cts.Dispose();
            }

            if (!ui.IsOpen || ui.Generation != generation) return;   // closed meanwhile
            if (result.Error != null || result.SettingsJson == null)
            {
                RenderUseCode(text);
                ui.SetNote(result.Error ?? "Whales' config storage didn't send the config.", StepOverlay.Amber);
                return;
            }
            SaveAndLoadSharedConfig(code, result.Name, result.SettingsJson, text);
        }

        /// <summary>Cleans the config like a downloaded one, saves it under a name of its own in bin\configs and loads it.</summary>
        private void SaveAndLoadSharedConfig(string code, string? sharedName, string settingsJson, string typed)
        {
            var ui = ShareUi;
            ConfigImportResult clean;
            try
            {
                clean = ConfigImport.Sanitize(settingsJson, _modelMenu.CurrentImportRules());
            }
            catch (Exception ex)
            {
                clean = new ConfigImportResult(null, 0, Array.Empty<string>(), $"The config for that code can't be used: {ex.Message}");
            }
            if (clean.Error != null)
            {
                RenderUseCode(typed);
                ui.SetNote(clean.Error, StepOverlay.Amber);
                return;
            }

            string fileName, path;
            try
            {
                Directory.CreateDirectory(Path.Combine("bin", "configs"));
                fileName = UniqueConfigFileName(ConfigNameFrom(sharedName));
                path = Path.Combine("bin", "configs", fileName);
                File.WriteAllText(path, clean.Json, new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RenderUseCode(typed);
                ui.SetNote($"Couldn't save the config in bin\\configs: {ex.Message}", StepOverlay.Amber);
                return;
            }

            LoadConfig(path, loading_from_configlist: true);
            Dictionary.lastLoadedConfig = fileName;
            UpdateStatus();
            LogManager.Log(LogManager.LogLevel.Info, $"Loaded config code {code} as {fileName}.", true, 3500);

            ui.SetBadge("✓", BadgeMode.Done);
            ui.Title = "Config loaded";
            ui.Text = $"Saved as {fileName} in bin\\configs and loaded. You can load it again any time from the Models page " +
                      "(Library, Configs tab). Your mouse device, board, COM port, capture method and display didn't change.";
            ui.SetExtra(null);
            ui.SetNote($"{clean.Kept} setting{(clean.Kept == 1 ? "" : "s")} set." + LeftOutText(clean), null);
            ui.SetButtons(("Close", true, CloseShareConfig));
        }

        #endregion

        #region Helpers

        private static string LeftOutText(ConfigImportResult clean)
        {
            if (clean.Removed.Count == 0) return "";
            const int shown = 6;
            string list = string.Join("; ", clean.Removed.Take(shown));
            return $"\nLeft out: {list}{(clean.Removed.Count > shown ? $" and {clean.Removed.Count - shown} more" : "")}.";
        }

        /// <summary>A file name from a config's name: characters Windows doesn't allow taken out, the default if nothing is left.</summary>
        internal static string ConfigNameFrom(string? typed)
        {
            string name = typed ?? "";
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c.ToString(), "");
            name = Regex.Replace(name, @"\s+", " ").Trim();
            if (name.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            name = name.TrimEnd('.', ' ');
            if (name.Length > MaxConfigNameLength) name = name[..MaxConfigNameLength].TrimEnd('.', ' ');
            if (name.Length == 0) return DefaultSharedName;

            // Windows' device names (CON, NUL, COM1...) can't be file names, with any extension after them, and spaces
            // before the first dot don't count: "nul .old" is NUL too
            string stem = name.Split('.')[0].TrimEnd();
            if (Regex.IsMatch(stem, @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                name = "Config " + name;
            return DownloadRules.IsSafeFileName(name + ".cfg") ? name : DefaultSharedName;
        }

        /// <summary>"name.cfg", or "name (2).cfg" and so on when that's taken: a shared config never replaces one you have.</summary>
        private static string UniqueConfigFileName(string name)
        {
            string candidate = name + ".cfg";
            for (int n = 2; File.Exists(Path.Combine("bin", "configs", candidate)); n++)
                candidate = $"{name} ({n}).cfg";
            return candidate;
        }

        /// <summary>The code on the clipboard (to fill in the box), else empty.</summary>
        private static string ClipboardCode()
        {
            try
            {
                return Clipboard.ContainsText() ? ConfigShareClient.FindCodeStrict(Clipboard.GetText()) ?? "" : "";
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                return "";   // another program has the clipboard open
            }
        }

        private void CancelShareRequest()
        {
            try { _shareCts?.Cancel(); } catch (ObjectDisposedException) { }
        }

        private void CloseShareConfig()
        {
            CancelShareRequest();
            _shareUi?.Close();
        }

        #endregion
    }
}
