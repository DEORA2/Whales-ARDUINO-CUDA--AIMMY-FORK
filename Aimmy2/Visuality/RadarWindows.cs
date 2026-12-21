using Class;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Whales2.Class;
using Whales2.Radar;
using Whales2.Theme;

namespace Visuality
{
    /// <summary>Where the in-game radar sits: a corner (or the middle) of the watched display, its size, offset and opacity.</summary>
    internal readonly record struct RadarPlacement(string Anchor, int SizePx, int OffsetX, int OffsetY, double Opacity)
    {
        public static readonly string[] Anchors = { "Top left", "Top right", "Bottom left", "Bottom right", "Top middle", "Bottom middle" };
    }

    /// <summary>The window flags the radar windows share: no taskbar button, never activated, left out of screen capture.</summary>
    internal static class RadarWindowFlags
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x8000000, WS_EX_APPWINDOW = 0x40000;
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
        private static bool _warned;

        /// <summary>
        /// Left out of screen capture, so the model never sees the radar (nor do recordings). <paramref name="clickThrough"/>:
        /// clicks go to the game, and it never takes focus (the overlay); the pop-out stays a normal, movable window.
        /// </summary>
        public static void Apply(IntPtr hwnd, bool clickThrough)
        {
            if (hwnd == IntPtr.Zero) return;
            int style = GetWindowLong(hwnd, GWL_EXSTYLE);
            int wanted = clickThrough
                ? (style | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) & ~WS_EX_APPWINDOW
                : (style | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
            if (wanted != style) SetWindowLong(hwnd, GWL_EXSTYLE, wanted);
            if (!SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE) && !_warned)
            {
                _warned = true;
                Other.LogManager.Log(Other.LogManager.LogLevel.Warning,
                    "This version of Windows can't hide the radar from screen capture, so the model may see it.");
            }
        }
    }

    /// <summary>
    /// The radar drawn over the game: click-through, never focused, always on top, left out of screen capture (the model
    /// never sees it). Shows over borderless and windowed games, not over exclusive fullscreen.
    /// </summary>
    internal sealed class RadarOverlayWindow : Window
    {
        private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;
        private static readonly IntPtr HWND_TOPMOST = new(-1);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private readonly DispatcherTimer _onTopTimer;
        private RadarPlacement _placement;
        private (int Left, int Top, int Width, int Height) _placedOn;
        private IntPtr _hwnd;

        public RadarView View { get; } = new() { Compact = true };

        public RadarOverlayWindow(RadarPlacement placement)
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
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            Title = "Whales radar";
            Content = View;
            _placement = placement;
            Opacity = Math.Clamp(placement.Opacity, 0.1, 1);

            // A game going fullscreen-borderless can push itself above topmost windows: put the radar back on top
            _onTopTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
            _onTopTimer.Tick += (_, _) => KeepOnTop();
            IsVisibleChanged += (_, _) => { if (IsVisible) _onTopTimer.Start(); else _onTopTimer.Stop(); };

            ThemeManager.ExcludeWindowFromBackground(this);
            SourceInitialized += (_, _) =>
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                RadarWindowFlags.Apply(_hwnd, clickThrough: true);
                Place();
            };
            DisplayManager.DisplayChanged += OnDisplayChanged;
        }

        public void Apply(RadarPlacement placement)
        {
            _placement = placement;
            Opacity = Math.Clamp(placement.Opacity, 0.1, 1);
            Place();
        }

        private static double ScaleX => WinAPICaller.scalingFactorX > 0 ? WinAPICaller.scalingFactorX : 1;
        private static double ScaleY => WinAPICaller.scalingFactorY > 0 ? WinAPICaller.scalingFactorY : 1;

        /// <summary>In the watched display's pixels, from its anchor and offsets (the offsets push inwards).</summary>
        private void Place()
        {
            int left = DisplayManager.ScreenLeft, top = DisplayManager.ScreenTop;
            int width = Math.Max(1, DisplayManager.ScreenWidth), height = Math.Max(1, DisplayManager.ScreenHeight);
            _placedOn = (left, top, width, height);
            int side = Math.Clamp(_placement.SizePx, 80, Math.Min(width, height));
            int ox = Math.Clamp(_placement.OffsetX, 0, Math.Max(0, width - side));
            int oy = Math.Clamp(_placement.OffsetY, 0, Math.Max(0, height - side));
            var (x, y) = _placement.Anchor switch
            {
                "Top right" => (left + width - side - ox, top + oy),
                "Bottom left" => (left + ox, top + height - side - oy),
                "Bottom right" => (left + width - side - ox, top + height - side - oy),
                "Top middle" => (left + (width - side) / 2, top + oy),
                "Bottom middle" => (left + (width - side) / 2, top + height - side - oy),
                _ => (left + ox, top + oy),
            };
            Left = x / ScaleX;
            Top = y / ScaleY;
            Width = side / ScaleX;
            Height = side / ScaleY;
            if (_hwnd != IntPtr.Zero) SetWindowPos(_hwnd, HWND_TOPMOST, x, y, side, side, SWP_NOACTIVATE);
        }

        private void KeepOnTop()
        {
            if (_hwnd == IntPtr.Zero) return;
            ShowInTaskbar = false;
            RadarWindowFlags.Apply(_hwnd, clickThrough: true);
            var bounds = (DisplayManager.ScreenLeft, DisplayManager.ScreenTop, Math.Max(1, DisplayManager.ScreenWidth), Math.Max(1, DisplayManager.ScreenHeight));
            if (bounds != _placedOn) Place();
            else SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        private void OnDisplayChanged(object? sender, DisplayChangedEventArgs e) =>
            // Raised inside DisplayManager's lock, possibly on a worker thread: never wait for the UI thread here
            Dispatcher.BeginInvoke(Place);

        protected override void OnClosed(EventArgs e)
        {
            _onTopTimer.Stop();
            DisplayManager.DisplayChanged -= OnDisplayChanged;
            base.OnClosed(e);
        }
    }

    /// <summary>
    /// The radar in its own window: a dark card with a title bar, dragged by its top, resized from its corner, optionally
    /// kept on top. Left out of screen capture like the overlay. Where it was is remembered while Whales runs.
    /// </summary>
    internal sealed class RadarPopoutWindow : Window
    {
        private readonly TextBlock _status;
        private readonly Border _dot;
        private static Rect? _lastBounds;

        public RadarView View { get; } = new();

        public RadarPopoutWindow(bool onTop)
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.CanResizeWithGrip;
            ShowInTaskbar = false;
            Topmost = onTop;
            Title = "Whales radar";
            MinWidth = 220;
            MinHeight = 250;
            Width = _lastBounds?.Width ?? 380;
            Height = _lastBounds?.Height ?? 420;
            // Back where it was, unless that's off every screen now (a monitor unplugged): it has no taskbar button to find it by
            if (_lastBounds is { } b && TitleBarOnAMonitor(b))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = b.Left;
                Top = b.Top;
            }
            else WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ThemeManager.ExcludeWindowFromBackground(this);

            var shell = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(6),
                Background = (Brush)Application.Current.FindResource("UI.Bg"),
                BorderBrush = (Brush)Application.Current.FindResource("UI.CardBorder"),
            };
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var bar = new Grid { Margin = new Thickness(12, 8, 6, 0), Background = Brushes.Transparent };
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            title.Children.Add(_dot);
            title.Children.Add(new TextBlock
            {
                Text = "Radar",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                FontFamily = (FontFamily)Application.Current.FindResource("UIHeadFont"),
                Foreground = (Brush)Application.Current.FindResource("UI.Text"),
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetColumn(title, 0);
            _status = new TextBlock
            {
                FontSize = 11,
                Margin = new Thickness(10, 0, 6, 0),
                Foreground = (Brush)Application.Current.FindResource("UI.TextDim"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(_status, 1);
            var close = new Button
            {
                Content = "\uE8BB",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 10,
                Width = 30,
                Height = 26,
                Style = (Style)Application.Current.FindResource("UI.CaptionButton"),
                ToolTip = "Close"
            };
            close.Click += (_, _) => Close();
            Grid.SetColumn(close, 2);
            bar.Children.Add(title);
            bar.Children.Add(_status);
            bar.Children.Add(close);
            bar.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };

            var host = new Border { Margin = new Thickness(10, 6, 10, 12), Child = View };
            Grid.SetRow(bar, 0);
            Grid.SetRow(host, 1);
            grid.Children.Add(bar);
            grid.Children.Add(host);
            shell.Child = grid;
            Content = shell;

            SourceInitialized += (_, _) => RadarWindowFlags.Apply(new WindowInteropHelper(this).Handle, clickThrough: false);
            Closing += (_, _) => _lastBounds = new Rect(Left, Top, Width, Height);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref NativeRect rect, uint flags);

        /// <summary>Whether a monitor shows the title bar of a window at <paramref name="b"/> (DIPs), so it can be dragged.</summary>
        private static bool TitleBarOnAMonitor(Rect b)
        {
            double sx = WinAPICaller.scalingFactorX > 0 ? WinAPICaller.scalingFactorX : 1;
            double sy = WinAPICaller.scalingFactorY > 0 ? WinAPICaller.scalingFactorY : 1;
            var strip = new NativeRect
            {
                Left = (int)((b.Left + 20) * sx),
                Top = (int)(b.Top * sy),
                Right = (int)(Math.Max(b.Left + 21, b.Right - 20) * sx),
                Bottom = (int)((b.Top + 30) * sy)
            };
            return MonitorFromRect(ref strip, 0 /* MONITOR_DEFAULTTONULL */) != IntPtr.Zero;
        }

        /// <summary>The title bar's status: a coloured dot and a short text.</summary>
        public void SetStatus(string text, Color dot)
        {
            _status.Text = text;
            var b = new SolidColorBrush(dot);
            b.Freeze();
            _dot.Background = b;
        }
    }
}
