using Other;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Visuality;
using Whales2.Class;
using Whales2.Other;
using Whales2.UILibrary;

namespace Whales2.Controls
{
    // The Community tab: models and configs from the community catalog on GitHub (AppInfo.CommunityCatalogUrl)
    public partial class ModelMenuControl
    {
        // Machine-local, next to the other bin files; never part of a shared config
        private const string CatalogCachePath = "bin\\cache\\community-catalog.json";
        private const string LibraryPath = "bin\\cache\\community-downloads.json";

        private static readonly Lazy<CommunityDownloader> Downloader = new(() => new CommunityDownloader());
        internal static CommunityDownloader SharedDownloader => Downloader.Value;

        private readonly List<CommunityEntryCard> _communityCards = new();
        private CommunityLibrary? _communityLibrary;
        private bool _communityRequested;
        private int _communityLoad;

        private CommunityLibrary Library => _communityLibrary ??= CommunityLibrary.Load(LibraryPath);

        private static string FolderFor(CatalogKind kind) => kind == CatalogKind.Model ? "bin/models" : "bin/configs";

        /// <summary>What a downloaded config may set: the app's own settings and the values of its fixed-list dropdowns.</summary>
        internal ConfigImportRules CurrentImportRules() =>
            CommunityConfigImport.RulesFrom(Dictionary.sliderSettings, Dictionary.dropdownState, _mainWindow?.DropdownChoices());

        private void OpenCommunityTab()
        {
            if (_communityRequested) return;
            _communityRequested = true;
            _ = LoadCommunityAsync(refresh: false);
        }

        private void CommunityRefresh_Click(object sender, RoutedEventArgs e)
        {
            if (_communityCards.Any(c => c.IsBusy))
            {
                new NoticeBar("Wait for the downloads to finish, then refresh the list.", 4000).Show();
                return;
            }
            _communityRequested = true;
            _ = LoadCommunityAsync(refresh: true);
        }

        private void CommunityShare_Click(object sender, RoutedEventArgs e) => OpenInBrowser(AppInfo.CommunitySubmitUrl);

        private void CommunityWebsite_Click(object sender, RoutedEventArgs e) => OpenInBrowser(AppInfo.CommunityPageUrl);

        private static void OpenInBrowser(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                new NoticeBar($"Couldn't open the browser: {ex.Message}", 5000).Show();
            }
        }

        private async Task LoadCommunityAsync(bool refresh)
        {
            int load = ++_communityLoad;
            CommunityRefreshButton.IsEnabled = false;
            CommunityStatus.Text = "Loading the community list...";
            try
            {
                var result = await SharedDownloader.LoadCatalogAsync(
                    new Uri(AppInfo.CommunityCatalogUrl), CatalogCachePath, refresh, AppInfo.Version, CancellationToken.None);
                if (load == _communityLoad) ShowCommunity(result);
            }
            catch (Exception ex)
            {
                if (load == _communityLoad) ShowCommunityMessage($"Couldn't load the community list: {ex.Message}", "");
            }
            finally
            {
                if (load == _communityLoad) CommunityRefreshButton.IsEnabled = true;
            }
        }

        private void ShowCommunity(CatalogLoad load)
        {
            const string NothingYet = "Nobody has shared a model or config here yet. Share yours and it shows up here for everyone.";

            if (load.NotPublished)
            {
                ShowCommunityMessage(NothingYet, "The community list is new.");
                return;
            }
            if (load.Result == null)
            {
                ShowCommunityMessage($"Couldn't load the community list. {load.Error}", "Press refresh to try again.");
                return;
            }
            if (load.Result.Error != null)
            {
                ShowCommunityMessage(load.Result.Error, load.Result.SchemaTooNew ? "Check for updates is in Settings." : "Press refresh to try again.");
                return;
            }

            if (load.Result.Skipped.Count > 0)
            {
                LogManager.Log(LogManager.LogLevel.Warning,
                    $"Community list: left out {load.Result.Skipped.Count} entries that didn't pass the checks: " +
                    string.Join("; ", load.Result.Skipped.Take(10)));
            }

            var entries = load.Result.Entries;
            if (entries.Count == 0)
            {
                ShowCommunityMessage(NothingYet, "The community list is new.");
                return;
            }

            BuildCommunityCards(entries);

            int models = entries.Count(e => e.Kind == CatalogKind.Model), configs = entries.Count - models;
            string count = $"{models} {(models == 1 ? "model" : "models")} and {configs} {(configs == 1 ? "config" : "configs")}";
            CommunityStatus.Text = load.Source == CatalogSource.StaleCache && load.SavedUtc is DateTime saved
                ? $"GitHub couldn't be reached, so this is the list from {saved.ToLocalTime():g}. {count}."
                : $"{count}. Each file is checked against its SHA-256 before it is saved.";
        }

        private void ShowCommunityMessage(string message, string status)
        {
            foreach (var card in _communityCards) card.DownloadClicked -= CommunityCard_DownloadClicked;
            _communityCards.Clear();
            CommunityList.Children.Clear();
            RebuildGameFilter(Array.Empty<CatalogEntry>());

            CommunityList.Children.Add(new TextBlock
            {
                Text = message,
                Style = TryFindResource("UI.Small") as Style,
                FontSize = 13,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(30, 30, 30, 0),
            });
            CommunityStatus.Text = status;
        }

        private void BuildCommunityCards(IReadOnlyList<CatalogEntry> entries)
        {
            foreach (var card in _communityCards) card.DownloadClicked -= CommunityCard_DownloadClicked;
            _communityCards.Clear();
            CommunityList.Children.Clear();

            var modelTitles = entries.Where(e => e.Kind == CatalogKind.Model).ToDictionary(e => e.Id, e => e.Title);
            var toCheck = new List<CommunityEntryCard>();
            foreach (var entry in entries.OrderBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase))
            {
                string? madeFor = entry.ModelId != null && modelTitles.TryGetValue(entry.ModelId, out var title) ? title : null;
                // A file with the entry's name may be a different model (many exports are called best.onnx), so only
                // a download remembered by the Community tab or a file with the same size and SHA-256 counts
                string? saved = Library.SavedFile(entry, FolderFor(entry.Kind));
                bool sameSize = saved == null && FileSize(Path.Combine(FolderFor(entry.Kind), entry.File)) == entry.Size;
                var card = new CommunityEntryCard(entry, madeFor, saved != null, saved != null && saved != entry.File ? saved : null);
                if (sameSize)
                {
                    card.ShowChecking();
                    toCheck.Add(card);
                }
                card.DownloadClicked += CommunityCard_DownloadClicked;
                _communityCards.Add(card);
                CommunityList.Children.Add(card);
            }
            if (toCheck.Count > 0) _ = CheckSameNamedFilesAsync(toCheck);

            CommunityList.Children.Add(new TextBlock
            {
                Name = "CommunityNoMatch",
                Text = "Nothing matches. Try another search or game.",
                Style = TryFindResource("UI.Small") as Style,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 24, 0, 0),
                Visibility = Visibility.Collapsed,
            });

            RebuildGameFilter(entries);
            ApplyCommunityFilter();
        }

        /// <summary>Hashes the files that have an entry's name and size, one at a time off the UI thread; a match is in the library.</summary>
        private async Task CheckSameNamedFilesAsync(List<CommunityEntryCard> cards)
        {
            foreach (var card in cards)
            {
                // The list was rebuilt meanwhile
                if (!_communityCards.Contains(card)) return;

                var entry = card.Entry;
                string path = Path.Combine(FolderFor(entry.Kind), entry.File);
                bool same;
                try
                {
                    same = await Task.Run(() => CommunityLibrary.HasSameBytes(path, entry.Size, entry.Sha256));
                }
                catch (Exception)
                {
                    same = false;
                }

                if (!_communityCards.Contains(card)) return;
                card.ShowInLibrary(same);
                if (same) Library.Remember(entry, entry.File);
            }
        }

        private static long FileSize(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? info.Length : -1;
            }
            catch (IOException) { return -1; }
            catch (UnauthorizedAccessException) { return -1; }
        }

        private void RebuildGameFilter(IReadOnlyList<CatalogEntry> entries)
        {
            string? selected = CommunityGameBox.SelectedIndex > 0 ? (CommunityGameBox.SelectedItem as ComboBoxItem)?.Content as string : null;

            CommunityGameBox.Items.Clear();
            CommunityGameBox.Items.Add(new ComboBoxItem { Content = "All games" });
            foreach (string game in CommunityCatalog.Games(entries))
                CommunityGameBox.Items.Add(new ComboBoxItem { Content = game });

            int keep = selected == null ? 0 : CommunityGameBox.Items.Cast<ComboBoxItem>()
                .Select((item, index) => (item, index))
                .FirstOrDefault(x => string.Equals(x.item.Content as string, selected, StringComparison.OrdinalIgnoreCase)).index;
            CommunityGameBox.SelectedIndex = keep;
        }

        private void CommunityFilter_Changed(object sender, RoutedEventArgs e)
        {
            // Also raised while the XAML is still being loaded
            if (!IsInitialized) return;
            if (e is SelectionChangedEventArgs) e.Handled = true;
            ApplyCommunityFilter();
        }

        private void ApplyCommunityFilter()
        {
            if (_communityCards.Count == 0) return;

            CatalogKind? kind = CommunityKindBox.SelectedIndex switch
            {
                1 => CatalogKind.Model,
                2 => CatalogKind.Config,
                _ => null,
            };
            string? game = CommunityGameBox.SelectedIndex > 0 ? (CommunityGameBox.SelectedItem as ComboBoxItem)?.Content as string : null;

            var visible = CommunityCatalog.Filter(_communityCards.Select(c => c.Entry), kind, game, CommunitySearchBox.Text)
                                          .Select(e => e.Id)
                                          .ToHashSet(StringComparer.Ordinal);
            foreach (var card in _communityCards)
                card.Visibility = visible.Contains(card.Entry.Id) ? Visibility.Visible : Visibility.Collapsed;

            foreach (var child in CommunityList.Children.OfType<TextBlock>())
                if (child.Name == "CommunityNoMatch")
                    child.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void CommunityCard_DownloadClicked(CommunityEntryCard card) => _ = DownloadCommunityEntryAsync(card);

        private async Task DownloadCommunityEntryAsync(CommunityEntryCard card)
        {
            if (card.IsBusy)
            {
                card.Stop();
                return;
            }

            var entry = card.Entry;
            if (entry.NeedsNewerApp) return;

            var download = card.Begin();
            CommunityDownloadResult result;
            try
            {
                // A different file with the entry's name stays as it is; the download gets "<name> (community)"
                var request = new CommunityDownload(
                    entry.Url, entry.File, entry.Kind, FolderFor(entry.Kind), entry.Size, entry.Sha256,
                    entry.Kind == CatalogKind.Config ? CurrentImportRules() : null,
                    SaveUnderFreeName: true);
                result = await SharedDownloader.DownloadAsync(request, new Progress<double>(card.SetProgress), download.Token);
            }
            catch (Exception ex)
            {
                result = new CommunityDownloadResult(DownloadStatus.Failed, $"Couldn't download {entry.File}: {ex.Message}");
            }

            string? savedName = result.Status == DownloadStatus.Done && result.Path != null ? Path.GetFileName(result.Path) : null;
            string? savedAs = savedName != null && savedName != entry.File ? savedName : null;
            if (savedName != null) Library.Remember(entry, savedName);
            card.End(result, savedAs);

            switch (result.Status)
            {
                case DownloadStatus.Done:
                    string hint = entry.Kind == CatalogKind.Model
                        ? "Find it under Local Models."
                        : "Find it under Local Configs; it doesn't change your device settings.";
                    if (savedAs != null) hint = $"You already had a different {entry.File}, so it's saved as {savedAs}. {hint}";
                    LogManager.Log(LogManager.LogLevel.Info, $"Downloaded {entry.Title} ({result.Message}). {hint}", true, 5000);
                    break;
                case DownloadStatus.AlreadyThere:
                    LogManager.Log(LogManager.LogLevel.Info, result.Message, true);
                    break;
                case DownloadStatus.Failed:
                    LogManager.Log(LogManager.LogLevel.Error, result.Message, true, 6000);
                    break;
            }
        }
    }
}
