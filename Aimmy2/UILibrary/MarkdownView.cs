using Whales2.Other;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Whales2.UILibrary
{
    /// <summary>Fonts and colours for <see cref="MarkdownView"/>. <see cref="From"/> takes them from the app's UI kit.</summary>
    internal sealed class MarkdownTheme
    {
        public FontFamily Font { get; init; } = new("Segoe UI");
        public FontFamily HeadFont { get; init; } = new("Segoe UI");
        public FontFamily MonoFont { get; init; } = new("Consolas");
        public double FontSize { get; init; } = 12.5;
        public Brush Text { get; init; } = Brushes.White;
        public Brush Soft { get; init; } = Brushes.LightGray;
        public Brush Dim { get; init; } = Brushes.Gray;
        public Brush CodeBack { get; init; } = Brushes.DimGray;
        public Brush Link { get; init; } = Brushes.DeepSkyBlue;
        /// <summary>A resource key the link colour follows instead of <see cref="Link"/> (the theme colour).</summary>
        public string? LinkResourceKey { get; init; }

        public static MarkdownTheme From(FrameworkElement owner)
        {
            T Find<T>(string key, T fallback) where T : class => owner.TryFindResource(key) as T ?? fallback;
            var defaults = new MarkdownTheme();
            return new MarkdownTheme
            {
                Font = Find("UIFont", defaults.Font),
                HeadFont = Find("UIHeadFont", defaults.HeadFont),
                MonoFont = Find("UIMonoFont", defaults.MonoFont),
                Text = Find<Brush>("UI.Text", defaults.Text),
                Soft = Find<Brush>("UI.TextSoft", defaults.Soft),
                Dim = Find<Brush>("UI.TextDim", defaults.Dim),
                CodeBack = Find<Brush>("UI.KeyBg", defaults.CodeBack),
                Link = Find<Brush>("ThemeColor", defaults.Link),
                LinkResourceKey = "ThemeColor"
            };
        }
    }

    /// <summary>
    /// Shows parsed Markdown (<see cref="MarkdownLite"/>) as text blocks: headings, paragraphs, bullet and numbered
    /// lists, tables as plain lines, code. Only links <see cref="MarkdownLite.IsAllowedLink"/> accepts can be clicked;
    /// others show their text, with the address in a tooltip.
    /// </summary>
    internal static class MarkdownView
    {
        public static StackPanel Render(IEnumerable<MdBlock> blocks, MarkdownTheme theme, Action<string> openLink)
        {
            var panel = new StackPanel();
            MdBlock? previous = null;
            foreach (var block in blocks)
            {
                var element = Block(block, previous, theme, openLink);
                if (element != null) panel.Children.Add(element);
                previous = block;
            }
            return panel;
        }

        private static FrameworkElement? Block(MdBlock block, MdBlock? previous, MarkdownTheme theme, Action<string> openLink)
        {
            bool first = previous == null;
            switch (block.Kind)
            {
                case MdBlockKind.Heading:
                {
                    var text = Text(block.Runs, theme, openLink, theme.Text);
                    text.FontFamily = theme.HeadFont;
                    text.FontWeight = FontWeights.SemiBold;
                    text.FontSize = block.Level switch { 1 => theme.FontSize + 4.5, 2 => theme.FontSize + 2.5, _ => theme.FontSize + 1 };
                    text.Margin = new Thickness(0, first ? 0 : 14, 0, 4);
                    return text;
                }
                case MdBlockKind.Bullet:
                case MdBlockKind.Numbered:
                {
                    var grid = new Grid { Margin = new Thickness(block.Level * 18, ListGap(previous), 0, 2) };
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(block.Kind == MdBlockKind.Numbered ? 22 : 16) });
                    grid.ColumnDefinitions.Add(new ColumnDefinition());
                    var marker = new TextBlock
                    {
                        Text = block.Kind == MdBlockKind.Numbered ? block.Marker ?? "•" : block.Level == 0 ? "•" : "◦",
                        FontFamily = theme.Font, FontSize = theme.FontSize, Foreground = theme.Dim
                    };
                    grid.Children.Add(marker);
                    var text = Text(block.Runs, theme, openLink, theme.Soft);
                    Grid.SetColumn(text, 1);
                    grid.Children.Add(text);
                    return grid;
                }
                case MdBlockKind.TableRow:
                {
                    var text = Text(block.Runs, theme, openLink, block.Header ? theme.Text : theme.Soft);
                    if (block.Header) text.FontWeight = FontWeights.SemiBold;
                    text.Margin = new Thickness(0, previous?.Kind == MdBlockKind.TableRow ? 2 : 6, 0, 2);
                    return text;
                }
                case MdBlockKind.Code:
                    return new Border
                    {
                        Background = theme.CodeBack, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6, 10, 6),
                        Margin = new Thickness(0, 6, 0, 6),
                        Child = new TextBlock
                        {
                            Text = block.Runs.Count > 0 ? block.Runs[0].Text : "", FontFamily = theme.MonoFont,
                            FontSize = theme.FontSize - 1, Foreground = theme.Soft, TextWrapping = TextWrapping.Wrap
                        }
                    };
                case MdBlockKind.Rule:
                    return new Border { Height = 1, Background = theme.Dim, Opacity = 0.35, Margin = new Thickness(0, 10, 0, 10) };
                default:
                {
                    var text = Text(block.Runs, theme, openLink, theme.Soft);
                    text.Margin = new Thickness(0, first ? 0 : 6, 0, 4);
                    return text;
                }
            }
        }

        private static double ListGap(MdBlock? previous) =>
            previous?.Kind is MdBlockKind.Bullet or MdBlockKind.Numbered ? 2 : previous == null ? 0 : 6;

        private static TextBlock Text(IReadOnlyList<MdRun> runs, MarkdownTheme theme, Action<string> openLink, Brush foreground)
        {
            var text = new TextBlock
            {
                FontFamily = theme.Font, FontSize = theme.FontSize, Foreground = foreground,
                TextWrapping = TextWrapping.Wrap, LineHeight = Math.Round(theme.FontSize * 1.45)
            };

            for (int i = 0; i < runs.Count; i++)
            {
                var run = runs[i];
                if (run.Url == null)
                {
                    text.Inlines.Add(Run(run, theme, inLink: false));
                    continue;
                }

                // Consecutive runs of one link (e.g. "**bold** text") become one link
                string url = run.Url;
                var parts = new List<Run> { Run(run, theme, inLink: true) };
                while (i + 1 < runs.Count && runs[i + 1].Url == url) parts.Add(Run(runs[++i], theme, inLink: true));

                if (MarkdownLite.IsAllowedLink(url))
                {
                    var link = new Hyperlink { ToolTip = url, Cursor = Cursors.Hand, TextDecorations = null };
                    link.Inlines.AddRange(parts);
                    if (theme.LinkResourceKey != null) link.SetResourceReference(TextElement.ForegroundProperty, theme.LinkResourceKey);
                    else link.Foreground = theme.Link;
                    link.MouseEnter += (_, _) => link.TextDecorations = TextDecorations.Underline;
                    link.MouseLeave += (_, _) => link.TextDecorations = null;
                    link.Click += (_, _) => openLink(url);
                    text.Inlines.Add(link);
                }
                else
                {
                    var span = new Span { ToolTip = url };
                    span.Inlines.AddRange(parts);
                    text.Inlines.Add(span);
                }
            }
            return text;
        }

        /// <param name="inLink">Inside a link the link's colour wins over bold text's brighter colour.</param>
        private static Run Run(MdRun part, MarkdownTheme theme, bool inLink)
        {
            var run = new Run(part.Text);
            if (part.Bold)
            {
                run.FontWeight = FontWeights.SemiBold;
                if (!inLink) run.Foreground = theme.Text;
            }
            if (part.Italic) run.FontStyle = FontStyles.Italic;
            if (part.Code)
            {
                run.FontFamily = theme.MonoFont;
                run.FontSize = theme.FontSize - 1;
                run.Background = theme.CodeBack;
            }
            return run;
        }
    }
}
