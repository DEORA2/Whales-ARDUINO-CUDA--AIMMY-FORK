using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Ellipse = System.Windows.Shapes.Ellipse;
using Rectangle = System.Windows.Shapes.Rectangle;
using Shape = System.Windows.Shapes.Shape;

namespace Whales2.UILibrary
{
    /// <summary>
    /// The animated card shown over the main window by the CUDA setup and the updater: a badge (glowing ring with
    /// a spinning comet while working), a title and text, an optional content slot, a list of steps with spinner
    /// and tick icons, a progress bar with a shimmer, a note, a footer line and buttons. Animations run at 30 fps.
    /// </summary>
    internal sealed class StepOverlay
    {
        internal enum BadgeMode { Info, Progress, Done, Warning }
        internal enum RowState { Waiting, Active, Done, Failed, Skipped }

        internal static readonly Color Green = Color.FromRgb(0x3D, 0xDC, 0x84);
        internal static readonly Color Amber = Color.FromRgb(0xFF, 0xB0, 0x3B);
        internal static readonly Color Red = Color.FromRgb(0xFF, 0x4D, 0x5E);
        private const double RingSize = 104, RingThickness = 7;

        private readonly FrameworkElement _owner;
        private readonly Func<Panel> _host;

        private Grid? _overlay;
        private Border? _card, _rowsBox;
        private TextBlock? _title, _text, _center, _footer, _note;
        private Ellipse? _ring, _comet, _glow;
        private Grid? _bar;
        private ScaleTransform? _barScale;
        private Rectangle? _shimmer;
        private StackPanel? _rows, _buttons;
        private ContentControl? _extra;
        private readonly Dictionary<string, (Border icon, TextBlock label, TextBlock status)> _rowMap = new();

        /// <param name="owner">The window whose resources (theme colour, fonts, styles) the card uses.</param>
        /// <param name="host">The panel the overlay is added to (the window's root grid).</param>
        internal StepOverlay(FrameworkElement owner, Func<Panel> host)
        {
            _owner = owner;
            _host = host;
        }

        /// <summary>The overlay exists (shown or hidden).</summary>
        internal bool IsOpen => _overlay != null;
        internal bool IsShown => _overlay is { Visibility: Visibility.Visible };

        /// <summary>Goes up each time a new overlay is built, so a delayed action can tell it is still the same one.</summary>
        internal int Generation { get; private set; }

        /// <summary>The last fraction given to <see cref="SetOverall"/> (0..1).</summary>
        internal double Overall { get; private set; }

        internal string Title { set { if (_title != null) _title.Text = value; } }
        internal string Text { set { if (_text != null) _text.Text = value; } }
        internal string Footer { set { if (_footer != null) _footer.Text = value; } }

        private T Res<T>(string key) => (T)_owner.FindResource(key);

        private TextBlock Small(string text, double size) => new() { Text = text, Style = Res<Style>("UI.Small"), FontSize = size };

        /// <summary>Builds the overlay if needed and shows it.</summary>
        internal void Show()
        {
            if (_overlay != null)
            {
                _overlay.Visibility = Visibility.Visible;
                return;
            }
            Build();
        }

        /// <summary>Hides the overlay but keeps it (and whatever it is doing) alive.</summary>
        internal void Hide()
        {
            if (_overlay != null) _overlay.Visibility = Visibility.Collapsed;
        }

        /// <summary>Fades the overlay out and removes it.</summary>
        internal void Close()
        {
            var overlay = _overlay;
            if (overlay == null) return;
            // Stop the repeating animations, or they keep running on the removed card
            (_comet?.RenderTransform as RotateTransform)?.BeginAnimation(RotateTransform.AngleProperty, null);
            _glow?.BeginAnimation(UIElement.OpacityProperty, null);
            (_shimmer?.RenderTransform as TranslateTransform)?.BeginAnimation(TranslateTransform.XProperty, null);
            foreach (var (icon, _, _) in _rowMap.Values)
                if (icon.Child is Grid { Children.Count: 2 } spinner && spinner.Children[1].RenderTransform is RotateTransform turn)
                    turn.BeginAnimation(RotateTransform.AngleProperty, null);
            _overlay = null;
            _rowMap.Clear();
            var host = _host();
            var fade = Fps30(new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180)));
            fade.Completed += (_, _) => host.Children.Remove(overlay);
            overlay.BeginAnimation(UIElement.OpacityProperty, fade);
        }

        private void Build()
        {
            Generation++;
            Overall = 0;
            var accent = Res<Brush>("ThemeColor");
            var themeColor = (accent as SolidColorBrush)?.Color ?? Colors.Crimson;

            // Badge: glow, track, progress ring, rotating comet, text in the middle
            var badge = new Grid { Width = 150, Height = 150, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 6) };
            _glow = new Ellipse
            {
                Width = 150, Height = 150, Opacity = 0.35,
                Fill = new RadialGradientBrush(Color.FromArgb(0x80, themeColor.R, themeColor.G, themeColor.B), Colors.Transparent)
            };
            badge.Children.Add(_glow);
            badge.Children.Add(new Ellipse { Width = RingSize, Height = RingSize, Stroke = Res<Brush>("UI.Box"), StrokeThickness = RingThickness });
            _ring = new Ellipse
            {
                Width = RingSize, Height = RingSize, StrokeThickness = RingThickness, Stroke = accent,
                StrokeDashCap = PenLineCap.Round, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(-90)
            };
            badge.Children.Add(_ring);
            _comet = new Ellipse
            {
                Width = RingSize + 22, Height = RingSize + 22, StrokeThickness = 3, Stroke = accent, Opacity = 0,
                StrokeDashArray = new DoubleCollection { 5, 200 }, StrokeDashCap = PenLineCap.Round,
                RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(0),
                Effect = new DropShadowEffect { Color = themeColor, BlurRadius = 10, ShadowDepth = 0, Opacity = 0.9 }
            };
            badge.Children.Add(_comet);
            _center = new TextBlock
            {
                FontFamily = Res<FontFamily>("UIHeadFont"), FontSize = 26, FontWeight = FontWeights.Bold, Foreground = Res<Brush>("UI.Text"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, 1)
            };
            badge.Children.Add(_center);

            _title = new TextBlock
            {
                FontFamily = Res<FontFamily>("UIHeadFont"), FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Res<Brush>("UI.Text"),
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
            };
            _text = Small("", 13);
            _text.TextWrapping = TextWrapping.Wrap;
            _text.TextAlignment = TextAlignment.Center;
            _text.Margin = new Thickness(6, 0, 6, 14);

            _extra = new ContentControl { Focusable = false, IsTabStop = false, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 12) };

            _rows = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
            _rowsBox = new Border
            {
                Background = Res<Brush>("UI.KeyBg"), BorderBrush = Res<Brush>("UI.Box"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 8, 14, 8), Child = _rows, Margin = new Thickness(0, 0, 0, 12),
                Visibility = Visibility.Collapsed
            };

            // Overall bar with a moving shimmer
            _barScale = new ScaleTransform(0, 1);
            var fill = new Rectangle { Fill = accent, RadiusX = 3, RadiusY = 3, RenderTransform = _barScale };
            _shimmer = new Rectangle
            {
                Width = 90, HorizontalAlignment = HorizontalAlignment.Left, RenderTransform = new TranslateTransform(-90, 0),
                Fill = new LinearGradientBrush(new GradientStopCollection
                {
                    new(Color.FromArgb(0, 255, 255, 255), 0), new(Color.FromArgb(0x55, 255, 255, 255), 0.5), new(Color.FromArgb(0, 255, 255, 255), 1)
                }, 0)
            };
            _bar = new Grid { Height = 6, ClipToBounds = true, Margin = new Thickness(2, 0, 2, 10), Visibility = Visibility.Collapsed };
            _bar.Children.Add(new Border { Background = Res<Brush>("UI.Box"), CornerRadius = new CornerRadius(3) });
            _bar.Children.Add(fill);
            _bar.Children.Add(_shimmer);

            _note = Small("", 11.5);
            _note.TextWrapping = TextWrapping.Wrap;
            _note.Margin = new Thickness(2, 0, 2, 12);
            _note.Visibility = Visibility.Collapsed;

            _footer = Small("", 12);
            _footer.VerticalAlignment = VerticalAlignment.Center;
            _footer.TextTrimming = TextTrimming.CharacterEllipsis;
            _buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var footer = new Grid();
            footer.ColumnDefinitions.Add(new ColumnDefinition());
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footer.Children.Add(_footer);
            Grid.SetColumn(_buttons, 1);
            footer.Children.Add(_buttons);

            var stack = new StackPanel();
            stack.Children.Add(badge);
            stack.Children.Add(_title);
            stack.Children.Add(_text);
            stack.Children.Add(_extra);
            stack.Children.Add(_rowsBox);
            stack.Children.Add(_bar);
            stack.Children.Add(_note);
            stack.Children.Add(footer);

            _card = new Border
            {
                Width = 600, MaxHeight = 760, Background = Res<Brush>("UI.CardBg"), BorderBrush = Res<Brush>("UI.CardBorder"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(16), Padding = new Thickness(28, 18, 28, 22),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = stack },
                Effect = new DropShadowEffect { BlurRadius = 40, ShadowDepth = 0, Opacity = 0.6, Color = Colors.Black },
                RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(0.96, 0.96)
            };

            _overlay = new Grid { Margin = new Thickness(8), Opacity = 0 };
            _overlay.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(0xC0, 0x05, 0x07, 0x08)), CornerRadius = new CornerRadius(14) });
            _overlay.Children.Add(_card);
            _host().Children.Add(_overlay);

            // Fade and scale in
            _overlay.BeginAnimation(UIElement.OpacityProperty, Fps30(new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))));
            var pop = Fps30(new DoubleAnimation(0.96, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut } });
            ((ScaleTransform)_card.RenderTransform).BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            ((ScaleTransform)_card.RenderTransform).BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        }

        internal static T Fps30<T>(T timeline) where T : Timeline
        {
            Timeline.SetDesiredFrameRate(timeline, 30);
            return timeline;
        }

        internal void SetBadge(string center, BadgeMode mode)
        {
            if (_ring == null || _center == null || _comet == null || _glow == null) return;
            var color = mode switch { BadgeMode.Done => Green, BadgeMode.Warning => Amber, _ => (Color?)null };

            if (color is Color c)
            {
                _ring.Stroke = new SolidColorBrush(c);
                _center.Foreground = new SolidColorBrush(c);
            }
            else
            {
                _ring.SetResourceReference(Shape.StrokeProperty, "ThemeColor");
                _center.Foreground = mode == BadgeMode.Info ? Res<Brush>("ThemeColor") : Res<Brush>("UI.Text");
            }
            _center.FontSize = center.Length > 3 ? 20 : 30;
            if (_center.Text != center)
            {
                _center.Text = center;
                if (mode != BadgeMode.Progress) PopCenter();
            }

            // Progress: an animated ring and a spinning comet; otherwise a full, still ring
            var rotate = (RotateTransform)_comet.RenderTransform;
            if (mode == BadgeMode.Progress)
            {
                _comet.Opacity = 1;
                rotate.BeginAnimation(RotateTransform.AngleProperty, Fps30(new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.6)) { RepeatBehavior = RepeatBehavior.Forever }));
                _glow.BeginAnimation(UIElement.OpacityProperty, Fps30(new DoubleAnimation(0.2, 0.55, TimeSpan.FromSeconds(1.2))
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } }));
                SetRing(Overall);
            }
            else
            {
                rotate.BeginAnimation(RotateTransform.AngleProperty, null);
                _comet.Opacity = 0;
                _glow.BeginAnimation(UIElement.OpacityProperty, null);
                _glow.Opacity = mode == BadgeMode.Done ? 0.45 : 0.3;
                SetRing(1);
            }
            if (color is Color glow) _glow.Fill = new RadialGradientBrush(Color.FromArgb(0x80, glow.R, glow.G, glow.B), Colors.Transparent);
            else if ((Res<Brush>("ThemeColor") as SolidColorBrush)?.Color is Color t) _glow.Fill = new RadialGradientBrush(Color.FromArgb(0x80, t.R, t.G, t.B), Colors.Transparent);
        }

        private void PopCenter()
        {
            if (_center?.RenderTransform is not ScaleTransform scale) return;
            var pop = Fps30(new DoubleAnimation(0.5, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = new BackEase { Amplitude = 0.6, EasingMode = EasingMode.EaseOut } });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        }

        /// <summary>The ring shows a fraction (0..1), easing to it.</summary>
        private void SetRing(double fraction)
        {
            if (_ring == null) return;
            double c = Math.PI * (RingSize - RingThickness) / RingThickness;
            if (_ring.StrokeDashArray == null || _ring.StrokeDashArray.Count != 2 || Math.Abs(_ring.StrokeDashArray[0] - c) > 0.001)
                _ring.StrokeDashArray = new DoubleCollection { c, c * 2 };
            double to = c * (1 - Math.Clamp(fraction, 0, 1));
            _ring.BeginAnimation(Shape.StrokeDashOffsetProperty,
                Fps30(new DoubleAnimation(to, TimeSpan.FromMilliseconds(350)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } }));
        }

        /// <summary>Overall progress (0..1): the ring, the bar and, while working, the percentage in the badge.</summary>
        internal void SetOverall(double fraction)
        {
            Overall = Math.Clamp(fraction, 0, 1);
            SetRing(Overall);
            if (_center != null && _comet?.Opacity > 0) _center.Text = $"{Math.Floor(Overall * 100)}%";
            SetBar(Overall);
        }

        /// <summary>Shows the bar at a fraction, or hides it (null).</summary>
        internal void SetBar(double? fraction)
        {
            if (_bar == null || _barScale == null || _shimmer == null) return;
            _bar.Visibility = fraction == null ? Visibility.Collapsed : Visibility.Visible;
            var shimmer = (TranslateTransform)_shimmer.RenderTransform;
            if (fraction == null || fraction >= 1)
            {
                shimmer.BeginAnimation(TranslateTransform.XProperty, null);
                _shimmer.Opacity = 0;
            }
            else if (_shimmer.Opacity == 0 || shimmer.HasAnimatedProperties == false)
            {
                _shimmer.Opacity = 1;
                shimmer.BeginAnimation(TranslateTransform.XProperty, Fps30(new DoubleAnimation(-90, 560, TimeSpan.FromSeconds(1.8)) { RepeatBehavior = RepeatBehavior.Forever }));
            }
            if (fraction is double f)
                _barScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                    Fps30(new DoubleAnimation(Math.Clamp(f, 0, 1), TimeSpan.FromMilliseconds(350)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } }));
        }

        internal void SetNote(string text, Color? color)
        {
            if (_note == null) return;
            _note.Text = text;
            _note.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
            if (color is Color c) _note.Foreground = new SolidColorBrush(c);
            else _note.ClearValue(TextBlock.ForegroundProperty);
        }

        /// <summary>Custom content between the text and the steps (null removes it).</summary>
        internal void SetExtra(UIElement? content)
        {
            if (_extra == null) return;
            _extra.Content = content;
            _extra.Visibility = content == null ? Visibility.Collapsed : Visibility.Visible;
        }

        internal void SetButtons(params (string label, bool primary, Action click)[] buttons)
        {
            if (_buttons == null) return;
            _buttons.Children.Clear();
            foreach (var (label, primary, click) in buttons)
            {
                var b = new Button { Content = label, Style = Res<Style>(primary ? "UI.PrimaryButton" : "UI.GhostButton"), Margin = new Thickness(8, 0, 0, 0) };
                b.Click += (_, _) => click();
                _buttons.Children.Add(b);
            }
        }

        internal void ClearRows()
        {
            _rows?.Children.Clear();
            _rowMap.Clear();
            if (_rowsBox != null) _rowsBox.Visibility = Visibility.Collapsed;
        }

        internal bool HasRow(string key) => _rowMap.ContainsKey(key);

        internal string? RowStatus(string key) => _rowMap.TryGetValue(key, out var row) ? row.status.Text : null;

        internal void AddRow(string key, string label, string status, RowState state)
        {
            if (_rows == null) return;
            if (_rowsBox != null) _rowsBox.Visibility = Visibility.Visible;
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
            var detail = Small(status, 12);
            detail.VerticalAlignment = VerticalAlignment.Center;
            detail.HorizontalAlignment = HorizontalAlignment.Right;
            detail.TextTrimming = TextTrimming.CharacterEllipsis;
            detail.Margin = new Thickness(16, 0, 0, 0);
            Grid.SetColumn(detail, 2);
            grid.Children.Add(detail);

            _rows.Children.Add(grid);
            _rowMap[key] = (icon, name, detail);
            SetRow(key, state, null);

            // Slide new rows in
            grid.RenderTransform = new TranslateTransform(0, 6);
            grid.BeginAnimation(UIElement.OpacityProperty, Fps30(new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240))));
            grid.RenderTransform.BeginAnimation(TranslateTransform.YProperty, Fps30(new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(240))));
        }

        internal void SetRow(string key, RowState state, string? status)
        {
            if (!_rowMap.TryGetValue(key, out var row)) return;
            if (status != null) row.status.Text = status;
            row.label.Opacity = state is RowState.Waiting or RowState.Skipped ? 0.6 : 1;

            // Only rebuild the icon when the state changes (keeps the spinner turning smoothly)
            if (row.icon.Tag is RowState current && current == state) return;
            row.icon.Tag = state;
            row.icon.Child = state switch
            {
                RowState.Active => Spinner(),
                RowState.Done => Dot(Green, "✓"),
                RowState.Failed => Dot(Red, "✕"),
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
    }
}
