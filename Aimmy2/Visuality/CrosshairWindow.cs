using Class;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Whales2.Class;
using Whales2.Theme;

namespace Visuality
{
    /// <summary>What the custom crosshair looks like. Sizes are in screen pixels, opacity is 0 to 1.</summary>
    internal readonly record struct CrosshairLook(string Style, double Size, double Thickness, double Gap, double Outline, double Opacity, Color Color)
    {
        public static readonly string[] Styles = { "Cross", "Cross and dot", "Dot", "Circle", "Circle and dot" };

        private bool HasCross => Style is "Cross" or "Cross and dot";
        private bool HasCircle => Style is "Circle" or "Circle and dot";
        private bool HasCentreDot => Style is "Cross and dot" or "Circle and dot";
        private bool IsDot => !HasCross && !HasCircle;

        /// <summary>Half the side of the square the crosshair fits in, outline and a little room included (screen pixels).</summary>
        public double Extent => (HasCross ? Gap + Size : HasCircle ? Size + Thickness : Size / 2) + Thickness + Outline + 2;

        public static CrosshairLook FromSettings()
        {
            string style = Dictionary.dropdownState.TryGetValue("Crosshair Style", out var s) && ((object?)s) is string text && Styles.Contains(text)
                ? text : Styles[0];
            Color color = Color.FromRgb(0x3D, 0xDC, 0x84);
            try
            {
                if (Dictionary.colorState.TryGetValue("Crosshair Color", out var c) && ((object?)c)?.ToString() is { Length: > 0 } hex
                    && ColorConverter.ConvertFromString(hex) is Color parsed)
                    color = parsed;
            }
            catch (FormatException) { }
            return new CrosshairLook(style,
                Number("Crosshair Size", 10, 1, 40),
                Number("Crosshair Thickness", 2, 1, 10),
                Number("Crosshair Gap", 4, 0, 30),
                Number("Crosshair Outline", 1, 0, 3),
                Number("Crosshair Opacity", 100, 10, 100) / 100,
                color);
        }

        private static double Number(string key, double fallback, double min, double max)
        {
            if (!Dictionary.sliderSettings.TryGetValue(key, out var value) || value == null) return fallback;
            double d;
            object? boxed = value;
            try { d = Convert.ToDouble(boxed, CultureInfo.InvariantCulture); }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException) { return fallback; }
            return double.IsFinite(d) ? Math.Clamp(Math.Round(d), min, max) : fallback;
        }

        /// <summary>
        /// The crosshair's shapes in a group of their own (so the opacity covers outline and colour together), centred on
        /// (cx, cy), a corner between four pixels. <paramref name="unit"/> is how many canvas units one screen pixel is;
        /// <paramref name="minLine"/> keeps lines and the outline at least that wide (for a scaled-down preview).
        /// </summary>
        public Canvas Draw(double cx, double cy, double unit, double minLine = 0)
        {
            var group = new Canvas { Opacity = Opacity, IsHitTestVisible = false };
            var fill = new SolidColorBrush(Color);
            fill.Freeze();
            var edge = new SolidColorBrush(Color.FromArgb(0xE6, 0x00, 0x00, 0x00));
            edge.Freeze();

            // An odd line width (or dot) is centred on a pixel, not on the corner between pixels: every edge then falls on
            // a whole pixel and nothing is rounded one way on one side and the other way on the other
            double half = (IsDot ? Size : Thickness) % 2 == 1 ? 0.5 * unit : 0;
            cx += half;
            cy += half;

            if (Outline > 0) AddShapes(group, cx, cy, unit, half, Math.Max(Outline * unit, minLine), minLine, edge);
            AddShapes(group, cx, cy, unit, half, 0, minLine, fill);
            return group;
        }

        private void AddShapes(Canvas group, double cx, double cy, double unit, double half, double grow, double minLine, Brush brush)
        {
            double t = Math.Max(Thickness * unit, minLine);

            if (HasCross)
            {
                // Measured from the edge of the centre pixel when it is one, so both sides get the same gap
                double gap = Gap * unit + half, arm = Size * unit;
                Bar(group, cx - gap - arm, cy - t / 2, arm, t, grow, brush);   // left
                Bar(group, cx + gap, cy - t / 2, arm, t, grow, brush);         // right
                Bar(group, cx - t / 2, cy - gap - arm, t, arm, grow, brush);   // up
                Bar(group, cx - t / 2, cy + gap, t, arm, grow, brush);         // down
            }
            if (HasCircle)
            {
                double radius = Size * unit, stroke = t + 2 * grow;
                var ring = new Ellipse { Width = 2 * radius + stroke, Height = 2 * radius + stroke, Stroke = brush, StrokeThickness = stroke };
                Place(group, ring, cx - radius - stroke / 2, cy - radius - stroke / 2);
            }
            if (HasCentreDot)
                Bar(group, cx - t / 2, cy - t / 2, t, t, grow, brush);
            if (IsDot)
            {
                double diameter = Math.Max(Size * unit, minLine) + 2 * grow;
                Place(group, new Ellipse { Width = diameter, Height = diameter, Fill = brush }, cx - diameter / 2, cy - diameter / 2);
            }
        }

        private static void Bar(Canvas group, double x, double y, double w, double h, double grow, Brush brush)
        {
            var bar = new Rectangle { Width = w + 2 * grow, Height = h + 2 * grow, Fill = brush, SnapsToDevicePixels = true };
            RenderOptions.SetEdgeMode(bar, EdgeMode.Aliased);   // crisp whole pixels, like a game's crosshair
            Place(group, bar, x - grow, y - grow);
        }

        private static void Place(Canvas group, UIElement element, double left, double top)
        {
            Canvas.SetLeft(element, left);
            Canvas.SetTop(element, top);
            group.Children.Add(element);
        }
    }

    /// <summary>
    /// Whales' own crosshair: a small square window centred on the display the model watches. Like the hotkey label it
    /// never takes focus, clicks go through it, and it is always left out of screen capture, so the model never sees it
    /// in the middle of its picture (recordings and streams don't either). Shows over borderless and windowed games,
    /// not over exclusive fullscreen.
    /// </summary>
    internal sealed class CrosshairWindow : Window
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x8000000;
        private const int WS_EX_APPWINDOW = 0x40000;
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
        private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;
        private static readonly IntPtr HWND_TOPMOST = new(-1);

        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private readonly Canvas _root;
        private readonly DispatcherTimer _onTopTimer;
        private CrosshairLook _look = CrosshairLook.FromSettings();
        private IntPtr _hwnd;
        private int _sidePx;
        private (int Left, int Top, int Width, int Height) _placedOn;
        private bool _warnedCapture;

        public CrosshairWindow()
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
            Title = "Whales crosshair";

            _root = new Canvas { IsHitTestVisible = false };
            Content = _root;

            // A game that goes fullscreen-borderless can push itself above topmost windows: put the crosshair back on top
            _onTopTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
            _onTopTimer.Tick += (_, _) => KeepOnTop();
            IsVisibleChanged += (_, _) =>
            {
                if (IsVisible) _onTopTimer.Start();
                else _onTopTimer.Stop();
            };

            ThemeManager.ExcludeWindowFromBackground(this);
            SourceInitialized += (_, _) =>
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                ApplyWindowFlags();
                Place();
            };
            DisplayManager.DisplayChanged += OnDisplayChanged;
            Redraw();
        }

        /// <summary>Draws it with <paramref name="look"/> and puts it back in the middle of the watched display.</summary>
        public void Apply(CrosshairLook look)
        {
            _look = look;
            Redraw();
            Place();
        }

        /// <summary>Hides only the drawing (while aiming), so the window doesn't come and go with every press.</summary>
        public void SetDrawingHidden(bool hidden) => _root.Visibility = hidden ? Visibility.Hidden : Visibility.Visible;

        private static double ScaleX => WinAPICaller.scalingFactorX > 0 ? WinAPICaller.scalingFactorX : 1;
        private static double ScaleY => WinAPICaller.scalingFactorY > 0 ? WinAPICaller.scalingFactorY : 1;

        private void Redraw()
        {
            // An even number of pixels, so the centre of the window is the centre of the display exactly
            _sidePx = 2 * (int)Math.Ceiling(_look.Extent);
            double unit = 1 / ScaleX;
            _root.Children.Clear();
            _root.Children.Add(_look.Draw(_sidePx / 2.0 * unit, _sidePx / 2.0 / ScaleY, unit));
        }

        /// <summary>Centred on the watched display, in its pixels (like the FOV overlay).</summary>
        private void Place()
        {
            int left = DisplayManager.ScreenLeft, top = DisplayManager.ScreenTop;
            int width = Math.Max(1, DisplayManager.ScreenWidth), height = Math.Max(1, DisplayManager.ScreenHeight);
            _placedOn = (left, top, width, height);
            int x = left + width / 2 - _sidePx / 2;
            int y = top + height / 2 - _sidePx / 2;

            Left = x / ScaleX;
            Top = y / ScaleY;
            Width = _sidePx / ScaleX;
            Height = _sidePx / ScaleY;
            if (_hwnd != IntPtr.Zero)
                SetWindowPos(_hwnd, HWND_TOPMOST, x, y, _sidePx, _sidePx, SWP_NOACTIVATE);
        }

        private void KeepOnTop()
        {
            if (_hwnd == IntPtr.Zero) return;
            ShowInTaskbar = false;
            ApplyWindowFlags();
            // A new resolution on the same display doesn't raise DisplayChanged: follow the display's bounds from here too
            var bounds = (DisplayManager.ScreenLeft, DisplayManager.ScreenTop,
                Math.Max(1, DisplayManager.ScreenWidth), Math.Max(1, DisplayManager.ScreenHeight));
            if (bounds != _placedOn) Place();
            else SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        /// <summary>Click-through, no taskbar button, never activated, and left out of screen capture (the model's too).</summary>
        private void ApplyWindowFlags()
        {
            if (_hwnd == IntPtr.Zero) return;
            int style = GetWindowLong(_hwnd, GWL_EXSTYLE);
            SetWindowLong(_hwnd, GWL_EXSTYLE,
                (style | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) & ~WS_EX_APPWINDOW);
            if (!SetWindowDisplayAffinity(_hwnd, WDA_EXCLUDEFROMCAPTURE) && !_warnedCapture)
            {
                // Windows before 10 version 2004 can't leave a window out of capture: the model would see it
                _warnedCapture = true;
                Other.LogManager.Log(Other.LogManager.LogLevel.Warning,
                    "This version of Windows can't hide the crosshair from screen capture, so the model sees it in the middle of its picture.");
            }
        }

        private void OnDisplayChanged(object? sender, DisplayChangedEventArgs e)
        {
            // Raised from a worker thread inside DisplayManager's lock: never wait for the UI thread here
            Dispatcher.BeginInvoke(() =>
            {
                Redraw();
                Place();
            });
        }

        protected override void OnClosed(EventArgs e)
        {
            _onTopTimer.Stop();
            DisplayManager.DisplayChanged -= OnDisplayChanged;
            base.OnClosed(e);
        }
    }
}
