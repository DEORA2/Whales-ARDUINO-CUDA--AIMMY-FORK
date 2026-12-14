using Class;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Whales2.Class;
using Whales2.Theme;
using Ellipse = System.Windows.Shapes.Ellipse;

namespace Visuality
{
    /// <summary>
    /// The small label at the top of the screen the model watches when a hotkey changes something you can't see from a
    /// game: aim assist on or off, the next model. It never takes focus, clicks go through it, and it is excluded from
    /// screen capture, so the model (and recordings) never see it. Like every overlay it shows over borderless and
    /// windowed games, not over exclusive fullscreen.
    /// </summary>
    internal sealed class HotkeyIndicator : Window
    {
        public static readonly Color OnColor = Color.FromRgb(0x3D, 0xDC, 0x84);
        public static readonly Color OffColor = Color.FromRgb(0xFF, 0x4D, 0x5E);

        private const double StripHeight = 72;      // DIPs: the window is a full-width strip, the label is centred in it
        private const double TopFraction = 0.05;    // of the display's height, from its top edge
        private const double FadeInMs = 110, HoldMs = 1300, FadeOutMs = 260;

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x8000000;
        private const int WS_EX_APPWINDOW = 0x40000;
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
        private const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
        private static readonly IntPtr HWND_TOPMOST = new(-1);

        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private static HotkeyIndicator? _instance;

        private readonly Border _pill;
        private readonly Ellipse _dot;
        private readonly TextBlock _label, _value;
        private readonly DispatcherTimer _hideTimer;
        private IntPtr _hwnd;

        /// <summary>Shows "label value" with a dot in <paramref name="accent"/>; a new call replaces the one on screen.</summary>
        public static void Flash(string label, string value, Color accent)
        {
            var app = Application.Current;
            if (app == null) return;
            if (!app.Dispatcher.CheckAccess())
            {
                app.Dispatcher.BeginInvoke(() => Flash(label, value, accent));
                return;
            }
            try
            {
                _instance ??= new HotkeyIndicator();
                _instance.Present(label, value, accent);
            }
            catch (Exception ex)
            {
                Other.LogManager.Log(Other.LogManager.LogLevel.Warning, $"The hotkey label couldn't be shown: {ex.Message}");
            }
        }

        /// <summary>Closes it for good (when Whales closes).</summary>
        public static void CloseIndicator()
        {
            try { _instance?.Close(); } catch { }
            _instance = null;
        }

        private HotkeyIndicator()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Focusable = false;
            Topmost = true;
            IsHitTestVisible = false;
            Title = "Whales hotkey";
            Width = 400;
            Height = StripHeight;

            _dot = new Ellipse { Width = 10, Height = 10, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            _label = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromArgb(0xDD, 0xFF, 0xFF, 0xFF)),
                FontSize = 15,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };
            _value = new TextBlock
            {
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 360,
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(_dot);
            row.Children.Add(_label);
            row.Children.Add(_value);

            _pill = new Border
            {
                CornerRadius = new CornerRadius(18),
                Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x12, 0x10, 0x14)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(16, 8, 18, 8),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 12, 0, 0),   // room for the glow above it
                Child = row,
                Opacity = 0,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 0, Opacity = 0.55 },
            };
            if (TryFindResource("UIFont") is FontFamily font)
                _label.FontFamily = _value.FontFamily = font;
            Content = new Grid { Children = { _pill } };

            _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(FadeInMs + HoldMs) };
            _hideTimer.Tick += (_, _) =>
            {
                _hideTimer.Stop();
                var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(FadeOutMs));
                fade.Completed += (_, _) =>
                {
                    // A newer label started while this one faded out: keep it
                    if (!_hideTimer.IsEnabled) Hide();
                };
                _pill.BeginAnimation(OpacityProperty, fade);
            };

            ThemeManager.ExcludeWindowFromBackground(this);
            SourceInitialized += (_, _) =>
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                ApplyWindowFlags();
            };
        }

        private void Present(string label, string value, Color accent)
        {
            _label.Text = label;
            _value.Text = value;
            _value.Foreground = new SolidColorBrush(accent);
            _dot.Fill = new SolidColorBrush(accent);
            _pill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x70, accent.R, accent.G, accent.B));
            ((System.Windows.Media.Effects.DropShadowEffect)_pill.Effect).Color = accent;

            // StreamGuard switched off resets every Whales window (taskbar button, capture affinity): set ours again
            ShowInTaskbar = false;
            if (!IsVisible) Show();
            ApplyWindowFlags();
            PlaceOnWatchedDisplay();

            _hideTimer.Stop();
            var fadeIn = new DoubleAnimation(1, TimeSpan.FromMilliseconds(FadeInMs));
            _pill.BeginAnimation(OpacityProperty, fadeIn);
            _hideTimer.Start();
        }

        /// <summary>Click-through, no taskbar button, never activated, and left out of screen capture (the model's too).</summary>
        private void ApplyWindowFlags()
        {
            if (_hwnd == IntPtr.Zero) return;
            int style = GetWindowLong(_hwnd, GWL_EXSTYLE);
            SetWindowLong(_hwnd, GWL_EXSTYLE,
                (style | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) & ~WS_EX_APPWINDOW);
            SetWindowDisplayAffinity(_hwnd, WDA_EXCLUDEFROMCAPTURE);
        }

        /// <summary>A strip across the top of the display the model watches (its pixels, like the FOV overlay).</summary>
        private void PlaceOnWatchedDisplay()
        {
            int left = DisplayManager.ScreenLeft, top = DisplayManager.ScreenTop;
            int width = Math.Max(1, DisplayManager.ScreenWidth), height = Math.Max(1, DisplayManager.ScreenHeight);
            double scaleX = WinAPICaller.scalingFactorX > 0 ? WinAPICaller.scalingFactorX : 1;
            double scaleY = WinAPICaller.scalingFactorY > 0 ? WinAPICaller.scalingFactorY : 1;
            int y = top + (int)Math.Round(height * TopFraction);
            int stripPx = (int)Math.Ceiling(StripHeight * scaleY);

            Left = left / scaleX;
            Top = y / scaleY;
            Width = width / scaleX;
            Height = StripHeight;
            if (_hwnd != IntPtr.Zero)
                SetWindowPos(_hwnd, HWND_TOPMOST, left, y, width, stripPx, SWP_NOACTIVATE);
        }
    }
}
