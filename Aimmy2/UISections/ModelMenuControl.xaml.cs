using Whales2.UILibrary;
using Whales2.Other;
using Other;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using Visuality;
using Whales2.Class;

namespace Whales2.Controls
{
    public partial class ModelMenuControl : UserControl
    {
        //--
        private readonly HashSet<string> _modelFileHashes = new();
        private readonly HashSet<string> _configFileHashes = new();
        //--
        private MainWindow? _mainWindow;
        private bool _isInitialized = false;
        private bool _storeLoaded = false;
        private readonly object _storeLock = new object();

        private static readonly Lazy<FileDownloader> Downloader = new(() => new FileDownloader());

        public ModelMenuControl()
        {
            InitializeComponent();
        }

        public void Initialize(MainWindow mainWindow)
        {
            if (_isInitialized) return;

            _mainWindow = mainWindow;
            _isInitialized = true;

            // Don't load store immediately - wait for tab to be clicked
        }

        // Expose controls for MainWindow to access
        public ListBox ModelListBoxControl => ModelListBox;
        public Label SelectedModelNotifierControl => SelectedModelNotifier;
        public ListBox ConfigsListBoxControl => ConfigsListBox;
        public Label SelectedConfigNotifierControl => SelectedConfigNotifier;
        public Label LackOfModelsTextControl => LackOfModelsText;
        public Label LackOfConfigsTextControl => LackOfConfigsText;
        public StackPanel ModelStoreScrollerControl => ModelStoreScroller;
        public StackPanel ConfigStoreScrollerControl => ConfigStoreScroller;
        public TextBox SearchBoxControl => SearchBox;
        public TextBox CSearchBoxControl => CSearchBox;
        public ScrollViewer ModelMenuScrollViewer => ModelMenu;

        // The lists from GitHub load the first time their tab is opened (GitHub's API allows 60 calls an hour)
        private void LibraryTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Selection changes of the lists and boxes inside the tabs bubble up to here too
            if (!ReferenceEquals(e.OriginalSource, LibraryTabs) || !_isInitialized) return;

            if (LibraryTabs.SelectedItem == AimmyModelsTab || LibraryTabs.SelectedItem == AimmyConfigsTab)
                _ = LoadStoreMenuAsync();
        }

        private async Task LoadStoreMenuAsync()
        {
            lock (_storeLock)
            {
                if (_storeLoaded) return;
                _storeLoaded = true;
            }

            ShowStoreMessage("Loading the Aimmy repository...", error: false);
            try
            {
                using var github = new GithubManager();
                var models = github.ListFolderFilesAsync(AppInfo.AimmyListUrl("models"));
                var configs = github.ListFolderFilesAsync(AppInfo.AimmyListUrl("configs"));
                await Task.WhenAll(models, configs);

                UpdateStoreDisplay(ModelStoreScroller, Downloadable(models.Result, "models"), "models");
                UpdateStoreDisplay(ConfigStoreScroller, Downloadable(configs.Result, "configs"), "configs");
            }
            catch (Exception e)
            {
                // The next visit to the tab, or Try again, asks GitHub again
                _storeLoaded = false;
                ShowStoreMessage($"Couldn't load the Aimmy repository: {e.Message}", error: true);
            }
        }

        /// <summary>Files of the folder's type and a sane size that aren't in the local folder yet, A to Z.</summary>
        private static List<RepoFile> Downloadable(IEnumerable<RepoFile> files, string folder)
        {
            var kind = folder == "configs" ? DownloadKind.Config : DownloadKind.Model;
            return files
                .Where(f => DownloadRules.IsFileFor(f.Name, kind) && f.Size > 0 && f.Size <= DownloadRules.MaxBytes(kind) &&
                            !File.Exists(Path.Combine("bin", folder, f.Name)))
                .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private void ShowStoreMessage(string text, bool error)
        {
            LackOfModelsText.Visibility = Visibility.Collapsed;
            LackOfConfigsText.Visibility = Visibility.Collapsed;
            foreach (var scroller in new[] { ModelStoreScroller, ConfigStoreScroller })
            {
                scroller.Children.Clear();
                var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(10, 20, 10, 0) };
                panel.Children.Add(new TextBlock
                {
                    Text = text,
                    Foreground = error ? new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x8A)) : Brushes.White,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center
                });
                if (error)
                {
                    var retry = new Button
                    {
                        Content = "Try again",
                        Style = TryFindResource("UI.GhostButton") as Style,
                        Margin = new Thickness(0, 10, 0, 0),
                        HorizontalAlignment = HorizontalAlignment.Center
                    };
                    retry.Click += (_, _) => _ = LoadStoreMenuAsync();
                    panel.Children.Add(retry);
                }
                scroller.Children.Add(panel);
            }
        }

        /// <summary>What a downloaded config may set: the app's own settings and the values of its fixed-list dropdowns.</summary>
        internal ConfigImportRules CurrentImportRules() =>
            ConfigImport.RulesFrom(Dictionary.sliderSettings, Dictionary.dropdownState, _mainWindow?.DropdownChoices());

        private void UpdateStoreDisplay(StackPanel scroller, List<RepoFile> items, string folder)
        {
            scroller.Children.Clear();

            if (items.Count > 0)
            {
                foreach (var item in items)
                    scroller.Children.Add(new ADownloadGateway(item, folder, Downloader.Value, CurrentImportRules));

                // Keep what was typed in the search box while the list loaded
                UpdateVisibilityBasedOnSearchText(folder == "configs" ? CSearchBox : SearchBox, scroller);
            }
            else if (folder == "configs")
            {
                LackOfConfigsText.Visibility = Visibility.Visible;
            }
            else
            {
                LackOfModelsText.Visibility = Visibility.Visible;
            }
        }

        private void OpenFolderB_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button clickedButton && clickedButton.Tag != null)
            {
                try
                {
                    var path = Path.Combine(Directory.GetCurrentDirectory(), "bin", clickedButton.Tag.ToString());
                    if (Directory.Exists(path))
                    {
                        Process.Start("explorer.exe", path);
                    }
                    else
                    {
                        new NoticeBar($"Directory not found: {path}", 5000).Show();
                    }
                }
                catch (Exception ex)
                {
                    new NoticeBar($"Failed to open folder: {ex.Message}", 5000).Show();
                }
            }
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateVisibilityBasedOnSearchText((TextBox)sender, ModelStoreScroller);
        }

        private void CSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateVisibilityBasedOnSearchText((TextBox)sender, ConfigStoreScroller);
        }

        private void LocalModelSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            FilterListBoxBySearch(ModelListBox, (TextBox)sender);
        }

        private void LocalConfigSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            FilterListBoxBySearch(ConfigsListBox, (TextBox)sender);
        }

        private void FilterListBoxBySearch(ListBox listBox, TextBox searchBox)
        {
            string searchText = searchBox.Text?.ToLower() ?? "";

            foreach (var item in listBox.Items)
            {
                if (listBox.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem listBoxItem)
                {
                    string contentText = item.ToString()?.ToLower() ?? "";
                    listBoxItem.Visibility = contentText.Contains(searchText)
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                }
            }
        }
        private void UpdateVisibilityBasedOnSearchText(TextBox textBox, Panel panel)
        {
            if (panel.Children.Count == 0) return;

            string searchText = textBox.Text?.ToLower() ?? "";
            Dispatcher.BeginInvoke(new Action(() =>
            {
                foreach (var child in panel.Children)
                {
                    if (child is ADownloadGateway item)
                    {
                        var title = item.Title.Content?.ToString()?.ToLower() ?? "";
                        item.Visibility = title.Contains(searchText) ? Visibility.Visible : Visibility.Collapsed;
                    }
                }
            }), DispatcherPriority.Input);
        }

        private void ModelListBox_DragOver(object sender, DragEventArgs e)
        {
            e.Handled = true;
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);
                bool valid = files.All(f => Path.GetExtension(f).Equals(".onnx", StringComparison.OrdinalIgnoreCase));
                e.Effects = valid ? DragDropEffects.Copy : DragDropEffects.None;
            }
            else
            {
                e.Effects = DragDropEffects.None;
            }
        }

        private void ModelListBox_Drop(object sender, DragEventArgs e) => MoveDroppedFiles(e, ".onnx", "bin/models", "model");

        private void ConfigsListBox_DragOver(object sender, DragEventArgs e)
        {
            e.Handled = true;
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);
                bool valid = files.All(f => Path.GetExtension(f).Equals(".cfg", StringComparison.OrdinalIgnoreCase));
                e.Effects = valid ? DragDropEffects.Copy : DragDropEffects.None;
            }
            else
            {
                e.Effects = DragDropEffects.None;
            }
        }


        private void ConfigsListBox_Drop(object sender, DragEventArgs e) => MoveDroppedFiles(e, ".cfg", "bin/configs", "config");

        /// <summary>
        /// Moves the dropped files of one type into the folder the list watches (the same relative folder FileManager
        /// watches and loads from); the folder watcher then adds them to the list. A name that is already taken gets
        /// "-DUPLICATED", plus a number when that is taken too.
        /// </summary>
        private static void MoveDroppedFiles(DragEventArgs e, string extension, string folder, string what)
        {
            e.Handled = true;
            if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;

            string capitalized = char.ToUpperInvariant(what[0]) + what[1..];
            string destDir;
            try
            {
                destDir = Path.GetFullPath(folder);
                Directory.CreateDirectory(destDir);
            }
            catch (Exception ex)
            {
                new NoticeBar($"Error moving {what}: {ex.Message}", 5000).Show();
                return;
            }

            foreach (string file in files)
            {
                if (!Path.GetExtension(file).Equals(extension, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    string source = Path.GetFullPath(file);
                    if (string.Equals(Path.GetDirectoryName(source), destDir, StringComparison.OrdinalIgnoreCase)) continue;

                    string name = Path.GetFileName(source);
                    string destPath = Path.Combine(destDir, name);
                    bool duplicate = File.Exists(destPath);
                    if (duplicate) destPath = FreeDuplicateName(destDir, name);

                    File.Move(source, destPath);
                    new NoticeBar(duplicate
                        ? $"Duplicate {what} renamed: {Path.GetFileName(destPath)}"
                        : $"{capitalized} moved: {Path.GetFileName(destPath)}", 3000).Show();
                }
                catch (Exception ex)
                {
                    new NoticeBar($"Error moving {what}: {ex.Message}", 5000).Show();
                }
            }
        }

        private static string FreeDuplicateName(string folder, string name)
        {
            string stem = Path.GetFileNameWithoutExtension(name), extension = Path.GetExtension(name);
            string candidate = Path.Combine(folder, $"{stem}-DUPLICATED{extension}");
            for (int i = 2; File.Exists(candidate); i++)
                candidate = Path.Combine(folder, $"{stem}-DUPLICATED-{i}{extension}");
            return candidate;
        }


    }
}