using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Whales2.Other;

namespace Whales2.UILibrary
{
    /// <summary>
    /// One entry of the Community tab: what it is, who made it, and a download button with a progress bar. The
    /// Community tab does the downloading and reports back through <see cref="Begin"/>, <see cref="SetProgress"/>
    /// and <see cref="End"/>.
    /// </summary>
    internal sealed class CommunityEntryCard : Border
    {
        public CatalogEntry Entry { get; }
        public bool IsBusy => _download != null;
        public event Action<CommunityEntryCard>? DownloadClicked;

        private readonly Button _button;
        private readonly ProgressBar _progress;
        private readonly TextBlock _status;
        private CancellationTokenSource? _download;

        /// <param name="madeFor">For a config: the title of the catalog model it was made for, when the catalog has it.</param>
        /// <param name="savedAs">When it is in the library under another file name than the entry's: that name.</param>
        public CommunityEntryCard(CatalogEntry entry, string? madeFor, bool inLibrary, string? savedAs = null)
        {
            Entry = entry;
            Background = new SolidColorBrush(Color.FromArgb(0x0E, 0xFF, 0xFF, 0xFF));
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
            BorderThickness = new Thickness(1);
            Margin = new Thickness(0, 0, 5, 6);
            Padding = new Thickness(12, 9, 10, 9);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            text.Children.Add(new TextBlock
            {
                Text = entry.Title,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = ResourceBrush("UI.Text", Colors.White),
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontFamily = Font(),
            });

            var meta = new List<string> { entry.Kind == CatalogKind.Model ? "Model" : "Config", entry.Game };
            if (entry.Author.Length > 0) meta.Add("by " + entry.Author);
            meta.Add(CommunityDownloader.FormatSize(entry.Size));
            text.Children.Add(Small(string.Join("  ·  ", meta), "UI.TextDim"));

            if (entry.Description.Length > 0)
            {
                text.Children.Add(new TextBlock
                {
                    Text = entry.Description,
                    FontSize = 12,
                    Foreground = ResourceBrush("UI.TextSoft", Colors.LightGray),
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxHeight = 48,
                    Margin = new Thickness(0, 4, 0, 0),
                    FontFamily = Font(),
                });
            }

            string? details = Details(entry, madeFor);
            if (details != null) text.Children.Add(Small(details, "UI.TextDim"));

            if (entry.NeedsNewerApp)
            {
                var needs = Small($"Needs Whales {entry.MinAppVersion} or newer. Update Whales in Settings to get it.", "UI.TextDim");
                needs.Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xA9, 0x3B));
                text.Children.Add(needs);
            }

            _status = Small("", "UI.TextDim");
            _status.Visibility = Visibility.Collapsed;
            text.Children.Add(_status);
            grid.Children.Add(text);

            var side = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Width = 120 };
            _button = new Button
            {
                Style = Application.Current?.TryFindResource("UI.GhostButton") as Style,
                Height = 30,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 12.5,
                ToolTip = $"{entry.File}\nSHA-256 {entry.Sha256}",
            };
            _button.Click += (_, _) => DownloadClicked?.Invoke(this);
            side.Children.Add(_button);

            _progress = new ProgressBar
            {
                Height = 3,
                Minimum = 0,
                Maximum = 100,
                Margin = new Thickness(2, 6, 2, 0),
                Visibility = Visibility.Collapsed,
            };
            _progress.SetResourceReference(Control.ForegroundProperty, "ThemeColor");
            side.Children.Add(_progress);
            Grid.SetColumn(side, 1);
            grid.Children.Add(side);

            Child = grid;
            ShowReady(inLibrary);
            if (inLibrary && savedAs != null) SetStatus($"In your library as {savedAs}.", error: false);
        }

        /// <summary>While Whales checks whether a file with the entry's name is this entry.</summary>
        public void ShowChecking()
        {
            _button.Content = "Checking...";
            _button.IsEnabled = false;
        }

        public void ShowInLibrary(bool inLibrary) => ShowReady(inLibrary);

        /// <summary>Starts the busy state; the token stops the download when the button is pressed again.</summary>
        public CancellationTokenSource Begin()
        {
            _download?.Dispose();
            _download = new CancellationTokenSource();
            _button.Content = "Stop";
            _button.IsEnabled = true;
            _progress.Value = 0;
            _progress.Visibility = Visibility.Visible;
            _status.Visibility = Visibility.Collapsed;
            return _download;
        }

        public void Stop() => _download?.Cancel();

        public void SetProgress(double fraction) => _progress.Value = Math.Clamp(fraction, 0, 1) * 100;

        /// <param name="savedAs">When the file was saved under another name than the entry's (that name was taken): the name used.</param>
        public void End(CommunityDownloadResult result, string? savedAs = null)
        {
            _download?.Dispose();
            _download = null;
            _progress.Visibility = Visibility.Collapsed;

            switch (result.Status)
            {
                case DownloadStatus.Done:
                    ShowReady(inLibrary: true);
                    SetStatus(savedAs != null ? $"Downloaded as {savedAs}. {result.Message}." : $"Downloaded. {result.Message}.", error: false);
                    break;
                case DownloadStatus.AlreadyThere:
                    ShowReady(inLibrary: true);
                    SetStatus(result.Message, error: false);
                    break;
                case DownloadStatus.Cancelled:
                    ShowReady(inLibrary: false);
                    break;
                default:
                    ShowReady(inLibrary: false);
                    _button.Content = "Try again";
                    SetStatus(result.Message, error: true);
                    break;
            }
        }

        private void ShowReady(bool inLibrary)
        {
            if (inLibrary)
            {
                _button.Content = "In your library";
                _button.IsEnabled = false;
            }
            else if (Entry.NeedsNewerApp)
            {
                _button.Content = "Needs update";
                _button.IsEnabled = false;
            }
            else
            {
                _button.Content = "Download";
                _button.IsEnabled = true;
            }
        }

        private void SetStatus(string message, bool error)
        {
            _status.Text = message;
            _status.Foreground = error ? new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x8A)) : ResourceBrush("UI.TextDim", Colors.Gray);
            _status.Visibility = Visibility.Visible;
        }

        private static string? Details(CatalogEntry entry, string? madeFor)
        {
            if (entry.Kind == CatalogKind.Config)
            {
                if (madeFor != null) return "Made for the model " + madeFor;
                return null;
            }

            var parts = new List<string>();
            if (entry.DynamicImageSize) parts.Add("Any image size");
            else if (entry.ImageSize is int size) parts.Add($"Image size {size}");
            if (entry.Classes.Count > 0)
            {
                string classes = string.Join(", ", entry.Classes.Take(6));
                if (entry.Classes.Count > 6) classes += $" and {entry.Classes.Count - 6} more";
                parts.Add((entry.Classes.Count == 1 ? "Class: " : "Classes: ") + classes);
            }
            return parts.Count > 0 ? string.Join("  ·  ", parts) : null;
        }

        private static TextBlock Small(string text, string brush) => new()
        {
            Text = text,
            FontSize = 11.5,
            Foreground = ResourceBrush(brush, Colors.Gray),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0),
            FontFamily = Font(),
        };

        private static Brush ResourceBrush(string key, Color fallback) =>
            Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

        private static FontFamily Font() =>
            Application.Current?.TryFindResource("UIFont") as FontFamily ?? new FontFamily("Segoe UI");
    }
}
