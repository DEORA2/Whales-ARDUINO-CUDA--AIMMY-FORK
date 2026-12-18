using Other;
using Whales2.Other;
using Whales2.UILibrary;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BadgeMode = Whales2.UILibrary.StepOverlay.BadgeMode;

namespace Whales2
{
    /// <summary>
    /// "What's new": every release of Whales with its notes, from GitHub's release list (kept in bin\releases.json).
    /// Opened from Settings, About and the updater; and once after an update, the new version's notes.
    /// </summary>
    public partial class MainWindow
    {
        private const string ChangelogPage = "What's new";
        private static readonly string ReleasesCachePath = Path.Combine("bin", "releases.json");
        private static readonly string LastVersionPath = Path.Combine("bin", "last_version.txt");
        // A fresh list at most every half hour: GitHub allows 60 unauthenticated requests an hour
        private static readonly TimeSpan ReleasesMaxAge = TimeSpan.FromMinutes(30);
        private const int ExpandedReleases = 3;

        // Read when the window is made, before the settings files are loaded (which creates them on a first start)
        private readonly bool _hadSettingsAtStart = File.Exists(Path.Combine("bin", "toggles.cfg"));

        private StackPanel? _changelogList;
        private TextBlock? _changelogStatus;
        private Button? _changelogBackToUpdate;
        private string? _changelogHighlight;
        /// <summary>The version the page was asked to show that wasn't in the list (its status line says so).</summary>
        private string? _changelogMissing;
        private bool _changelogLoading;
        private Task<ReleaseList>? _releasesFetch;
        private ReleaseList? _shownReleases;

        /// <summary>Opens the "What's new" page; <paramref name="version"/> scrolls to that release and opens its notes.</summary>
        internal void ShowChangelog(string? version = null)
        {
            if (!_pagesBuilt) return;
            if (!_pages.ContainsKey(ChangelogPage))
            {
                PageSubtitles.TryAdd(ChangelogPage, "Every release of Whales and what changed in it");
                SimplePageSubtitles.TryAdd(ChangelogPage, "What changed in each version of Whales");
                _pages[ChangelogPage] = BuildChangelogPage();
            }
            _changelogHighlight = version?.Trim().TrimStart('v', 'V');
            if (_changelogBackToUpdate != null)
                _changelogBackToUpdate.Visibility = _updateUi is { IsOpen: true, IsShown: false } ? Visibility.Visible : Visibility.Collapsed;
            ShowPage(ChangelogPage);
            _ = LoadChangelogAsync(force: false);
        }

        /// <summary>The updater's "What's new": the notes in Whales. <paramref name="keepUpdate"/>: hide the update window, the page can go back to it.</summary>
        private void OpenChangelogFromUpdater(string version, bool keepUpdate)
        {
            if (keepUpdate) Upd.Hide();
            else CloseUpdateOverlay();
            RefreshUpdateChip();
            ShowChangelog(version);
        }

        private FrameworkElement BuildChangelogPage()
        {
            var root = new StackPanel { Margin = PageMargin };

            var bar = new DockPanel { LastChildFill = false, Margin = new Thickness(4, 0, 4, 12) };
            var back = MakeButton("Back to Settings", () => ShowPage("Settings"));
            bar.Children.Add(back);
            _changelogBackToUpdate = MakeButton("Back to the update", () =>
            {
                _changelogBackToUpdate!.Visibility = Visibility.Collapsed;
                Upd.Show();
                RefreshUpdateChip();
            }, primary: true);
            _changelogBackToUpdate.Margin = new Thickness(8, 0, 0, 0);
            _changelogBackToUpdate.Visibility = Visibility.Collapsed;
            bar.Children.Add(_changelogBackToUpdate);
            var github = MakeButton("Releases on GitHub", () => OpenUrl(AppInfo.RepoUrl + "/releases"));
            DockPanel.SetDock(github, Dock.Right);
            bar.Children.Add(github);
            var refresh = MakeButton("Refresh", () => _ = LoadChangelogAsync(force: true));
            refresh.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(refresh, Dock.Right);
            bar.Children.Add(refresh);
            root.Children.Add(bar);

            _changelogStatus = MakeSmall("", 12.5);
            _changelogStatus.Margin = new Thickness(6, 0, 6, 12);
            root.Children.Add(_changelogStatus);

            _changelogList = new StackPanel();
            root.Children.Add(_changelogList);
            // Registered with no cap (its Full-layout width), then narrowed if it opens in the Simple layout
            var page = MakeScrollPage(root);
            if (SimpleLayout) root.MaxWidth = SimpleLayoutWidth;
            return page;
        }

        /// <summary>The release list, from the saved copy while it's fresh; one request at a time for the page and "What's new".</summary>
        private Task<ReleaseList> FetchReleasesAsync(bool force)
        {
            if (_releasesFetch is { IsCompleted: false } running) return running;
            return _releasesFetch = githubManager.GetReleasesAsync(AppInfo.RepoOwner, AppInfo.RepoName, ReleasesCachePath, ReleasesMaxAge, force);
        }

        /// <summary>
        /// The release list when a version is wanted from it. A saved copy without that version may be from before it
        /// was released, so GitHub is asked again (with the saved ETag, that costs nothing when the list didn't
        /// change). <c>Answered</c>: the list is GitHub's answer just now, so a version that isn't in it has no release.
        /// </summary>
        private async Task<(ReleaseList List, bool Answered)> FetchReleasesWithAsync(string version, bool force)
        {
            var asked = DateTime.UtcNow;
            var list = await FetchReleasesAsync(force);
            if (ReleaseNotesParser.Find(list.Releases, version) != null) return (list, true);
            // GitHub's answers are stamped when they arrive; the saved copy keeps the time it was fetched
            if (list.Warning == null && list.FetchedUtc < asked)
            {
                asked = DateTime.UtcNow;
                list = await FetchReleasesAsync(force: true);
            }
            return (list, list.Warning == null && list.FetchedUtc >= asked);
        }

        private async Task LoadChangelogAsync(bool force)
        {
            if (_changelogLoading || _changelogList == null || _changelogStatus == null) return;
            _changelogLoading = true;
            bool empty = _changelogList.Children.Count == 0;
            if (empty || force) SetChangelogStatus("Getting the releases from GitHub…", null);
            try
            {
                var list = _changelogHighlight is { } wanted
                    ? (await FetchReleasesWithAsync(wanted, force)).List
                    : await FetchReleasesAsync(force);
                RenderReleases(list);
            }
            catch (Exception ex)
            {
                if (_changelogList.Children.Count == 0)
                    SetChangelogStatus($"Couldn't get the releases from GitHub: {ex.Message} Try Refresh, or open them on GitHub.", StepOverlay.Amber);
                else
                    SetChangelogStatus($"Couldn't refresh the list: {ex.Message}", StepOverlay.Amber);
            }
            finally
            {
                _changelogLoading = false;
            }
        }

        private void SetChangelogStatus(string text, Color? color)
        {
            if (_changelogStatus == null) return;
            _changelogStatus.Text = text;
            if (color is Color c) _changelogStatus.Foreground = new SolidColorBrush(c);
            else _changelogStatus.Foreground = Res<Brush>("UI.TextDim");
        }

        private void RenderReleases(ReleaseList list)
        {
            if (_changelogList == null) return;
            // The same list again (the saved copy is still fresh): keep the cards as they are, opened notes included
            if (_changelogHighlight == null && _changelogMissing == null && _changelogList.Children.Count > 0 && _shownReleases is { } shown &&
                shown.FetchedUtc == list.FetchedUtc && shown.Releases.Count == list.Releases.Count && shown.Warning == list.Warning)
                return;
            _shownReleases = list;
            _changelogList.Children.Clear();

            // A copy saved by an older Whales can still have releases in it whose tag isn't a version
            var releases = ReleaseNotesParser.WhalesReleases(list.Releases);
            var latest = ReleaseNotesParser.Latest(releases);
            string fetched = list.FetchedUtc.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture);
            if (list.Warning != null)
                SetChangelogStatus($"Showing the list from {fetched}. {list.Warning}", StepOverlay.Amber);
            else
                SetChangelogStatus(releases.Count == 0
                    ? "No releases yet."
                    : $"{releases.Count} releases, newest first. You have v{AppInfo.Version}, the {AppInfo.Build} build.", null);

            FrameworkElement? target = null;
            for (int i = 0; i < releases.Count; i++)
            {
                var release = releases[i];
                bool highlighted = _changelogHighlight != null && ReleaseNotesParser.Find(new[] { release }, _changelogHighlight) != null;
                var card = ReleaseCard(release, release == latest, expanded: i < ExpandedReleases || highlighted);
                _changelogList.Children.Add(card);
                if (highlighted) target = card;
            }

            _changelogMissing = target == null ? _changelogHighlight : null;
            if (_changelogMissing != null)
            {
                SetChangelogStatus(list.Warning != null
                    ? $"Showing the list from {fetched}, which doesn't have v{_changelogHighlight} yet. {list.Warning}"
                    : $"GitHub has no release notes for v{_changelogHighlight} yet. {releases.Count} releases, newest first.", StepOverlay.Amber);
            }
            if (target != null)
            {
                _changelogHighlight = null;
                // After layout: the release's card at the top of the page
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (_pages.GetValueOrDefault(ChangelogPage) is not ScrollViewer scroll || !target.IsVisible) return;
                    double top = target.TransformToAncestor(scroll).Transform(new Point(0, 0)).Y;
                    scroll.ScrollToVerticalOffset(Math.Max(0, scroll.VerticalOffset + top - 8));
                }));
            }
        }

        private Border ReleaseCard(ReleaseNotes release, bool isLatest, bool expanded)
        {
            var titleRow = new WrapPanel { Orientation = Orientation.Horizontal };
            titleRow.Children.Add(new TextBlock
            {
                Text = release.Tag.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? release.Tag : release.ParsedVersion != null ? "v" + release.Tag : release.Tag,
                Style = Res<Style>("UI.CardTitle"), VerticalAlignment = VerticalAlignment.Center
            });
            if (release.PublishedAt is { } published)
            {
                var date = MakeSmall(" · " + published.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture), 12.5);
                date.VerticalAlignment = VerticalAlignment.Center;
                titleRow.Children.Add(date);
            }
            bool installed = release.ParsedVersion != null && UpdateManager.CompareVersions(release.Version, AppInfo.Version) == 0;
            if (installed) titleRow.Children.Add(ReleaseTag("Installed", accent: false));
            if (isLatest) titleRow.Children.Add(ReleaseTag("Latest", accent: true));
            if (release.Prerelease) titleRow.Children.Add(ReleaseTag("Pre-release", accent: false));

            var header = new DockPanel { Margin = new Thickness(18, 16, 18, 4) };
            if (MarkdownLite.IsAllowedLink(release.PageUrl))
            {
                var page = new Hyperlink(new Run("On GitHub")) { TextDecorations = null, Cursor = Cursors.Hand, ToolTip = release.PageUrl };
                page.SetResourceReference(TextElement.ForegroundProperty, "ThemeColor");
                page.Click += (_, _) => OpenReleaseLink(release.PageUrl);
                var pageText = MakeSmall("", 12);
                pageText.Inlines.Add(page);
                pageText.VerticalAlignment = VerticalAlignment.Center;
                pageText.Margin = new Thickness(12, 0, 0, 0);
                DockPanel.SetDock(pageText, Dock.Right);
                header.Children.Add(pageText);
            }
            header.Children.Add(titleRow);

            var stack = new StackPanel();
            stack.Children.Add(header);
            if (release.Summary.Length > 0)
                stack.Children.Add(new TextBlock { Text = release.Summary, Style = Res<Style>("UI.CardSubtitle"), Margin = new Thickness(18, 2, 18, 4) });

            var body = new Border { Padding = new Thickness(18, 8, 18, 16) };
            if (expanded) body.Child = ReleaseNotesView(release);
            else
            {
                var show = MakeButton("Show what changed", () => body.Child = ReleaseNotesView(release));
                show.HorizontalAlignment = HorizontalAlignment.Left;
                body.Child = show;
            }
            stack.Children.Add(body);
            return new Border { Style = Res<Style>("UI.Card"), Child = stack };
        }

        private Border ReleaseTag(string text, bool accent)
        {
            var label = MakeSmall(text, 10.5);
            var tag = new Border
            {
                CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 1, 7, 2), Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center, Child = label
            };
            if (accent)
            {
                tag.SetResourceReference(Border.BackgroundProperty, "ThemeColorTransparent");
                label.SetResourceReference(TextBlock.ForegroundProperty, "ThemeColor");
            }
            else tag.Background = Res<Brush>("UI.Box");
            return tag;
        }

        /// <summary>A release's notes, without the heading that repeats its title.</summary>
        private FrameworkElement ReleaseNotesView(ReleaseNotes release)
        {
            var blocks = MarkdownLite.Parse(release.Body);
            if (blocks.Count > 0 && blocks[0].Kind == MdBlockKind.Heading && blocks[0].Level == 1)
            {
                string heading = MarkdownLite.PlainText(blocks[0].Runs).Trim();
                if (heading.Equals(release.Name.Trim(), StringComparison.OrdinalIgnoreCase) ||
                    ReleaseNotesParser.Summary(heading, release.Tag) != heading)
                    blocks.RemoveAt(0);
            }
            if (blocks.Count == 0) return MakeSmall("No notes for this release.", 12.5);
            return MarkdownView.Render(blocks, MarkdownTheme.From(this), OpenReleaseLink);
        }

        private static void OpenReleaseLink(string url)
        {
            if (MarkdownLite.IsAllowedLink(url)) OpenUrl(url);
        }

        #region What's new after an update

        /// <summary>
        /// On start: after an update (the version went up since the last start), shows that version's notes once.
        /// The version is saved in bin\last_version.txt.
        /// </summary>
        private async Task ShowWhatsNewAfterUpdateAsync()
        {
            try
            {
                string? last = null;
                try { if (File.Exists(LastVersionPath)) last = File.ReadAllText(LastVersionPath).Trim(); } catch { }
                // No saved version: an update from before this was saved counts, a first start doesn't
                bool updated = string.IsNullOrEmpty(last) ? _hadSettingsAtStart : UpdateManager.CompareVersions(last, AppInfo.Version) < 0;
                if (!updated)
                {
                    SaveLastVersion();
                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(2));   // the CUDA setup and the update check speak first
                ReleaseList list;
                bool answered;
                try { (list, answered) = await FetchReleasesWithAsync(AppInfo.Version, force: false); }
                catch { return; }   // offline: next start
                var release = ReleaseNotesParser.Find(list.Releases, AppInfo.Version);
                if (release == null)
                {
                    // No release for this version (a build of your own), but only GitHub's answer can say so: a saved
                    // copy, or one shown because GitHub couldn't be asked, may be from before it was released
                    if (answered) SaveLastVersion();
                    return;
                }

                // Never over another window: wait for it to close, then show, or try next start
                for (int i = 0; i < 120 && (OverlayShown() || _updateUi?.IsOpen == true); i++) await Task.Delay(1000);
                if (OverlayShown() || _updateUi?.IsOpen == true) return;
                RenderWhatsNew(release);
                SaveLastVersion();
            }
            catch (Exception ex)
            {
                LogManager.Log(LogManager.LogLevel.Warning, $"Couldn't show what's new: {ex.Message}");
            }
        }

        private static void SaveLastVersion()
        {
            try { File.WriteAllText(LastVersionPath, AppInfo.Version); } catch { }
        }

        /// <summary>A card over the window (update, CUDA setup, Arduino setup...) is showing.</summary>
        private bool OverlayShown() =>
            Content is Panel root && root.Children.OfType<UIElement>().Any(c => c != ShellBorder && c.Visibility == Visibility.Visible);

        private void RenderWhatsNew(ReleaseNotes release)
        {
            string version = release.Version;
            Upd.Show();
            Upd.SetBadge(version.Length is > 0 and <= 7 ? version : "NEW", BadgeMode.Info);
            Upd.Title = $"What's new in v{version}";
            Upd.Text = release.Summary.Length > 0 ? release.Summary : $"Whales was updated to v{version}.";
            Upd.ClearRows();
            Upd.SetExtra(ReleaseNotesView(release));
            Upd.SetNote("", null);
            Upd.SetBar(null);
            Upd.Footer = release.PublishedAt is { } published ? "Released " + published.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture) : "";
            Upd.SetButtons(("All releases", false, () => OpenChangelogFromUpdater(version, keepUpdate: false)), ("Close", true, CloseUpdateOverlay));
        }

        #endregion
    }
}
