using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Whales2.Theme;

namespace Whales2.UILibrary
{
    public enum BoardKind { ArduinoLeonardo, Rp2350 }

    public enum BoardState
    {
        Idle,        // nothing happening
        Waiting,     // waiting for the board or the mouse
        WaitingBoot, // RP2350: waiting for BOOT mode (the BOOT button glows)
        Live,        // connected; Pulse() shows each mouse report
        Recording,   // recording an action
        Building,    // compiling on the PC
        Uploading,   // PC → board (upload / flash)
        Downloading, // board → PC (firmware backup)
        Done,
        Error
    }

    /// <summary>
    /// Animated picture of the setup: mouse → board → PC, for the sketch builder (Arduino Leonardo + USB Host Shield)
    /// and the RP2350 setup page. Packets travel along the cables, LEDs blink and a badge shows the result.
    /// All motion uses WPF animations at 30 fps and stops while the control is hidden.
    /// </summary>
    public sealed class BoardAnimation : Border
    {
        private const double W = 760, H = 190;
        private const int Fps = 30;

        private readonly BoardKind _kind;
        private readonly Canvas _canvas = new() { Width = W, Height = H, ClipToBounds = true };
        private readonly TextBlock _title = new(), _subtitle = new();

        private readonly SolidColorBrush _accent = new(ThemeManager.ThemeColor);
        private readonly SolidColorBrush _cableBrush = new(Color.FromRgb(0x2A, 0x34, 0x3A));
        private static readonly Color Green = Color.FromRgb(0x3D, 0xDC, 0x84);
        private static readonly Color Amber = Color.FromRgb(0xFF, 0xB0, 0x3B);
        private static readonly Color Red = Color.FromRgb(0xFF, 0x4D, 0x5E);

        private readonly PathGeometry _mouseCable, _pcCable, _pcCableReverse;
        private readonly Path _mouseCablePath, _pcCablePath;
        private readonly Ellipse _glow;
        private readonly Ellipse _ledPower, _ledRx, _ledTx, _ledStatus;
        private readonly FrameworkElement? _bootButton;
        private readonly Rectangle _screenBar;
        private readonly Path _mouseLeftButton;
        private readonly Border _badge;
        private readonly TextBlock _badgeText;
        private readonly Ellipse _badgeDot;

        private readonly List<Ellipse> _flowPackets = new();
        private readonly List<Ellipse> _pulsePackets = new();
        private BoardState _state = BoardState.Idle;
        private DateTime _lastPulse;
        private bool _shown;

        public BoardState State => _state;

        public BoardAnimation(BoardKind kind)
        {
            _kind = kind;
            Background = new SolidColorBrush(Color.FromRgb(0x0D, 0x11, 0x14));
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x1E, 0x26, 0x2B));
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(10);
            Margin = new Thickness(14, 4, 14, 10);
            Padding = new Thickness(0, 6, 0, 12);

            // Cables (drawn first so the devices sit on top)
            _mouseCable = Geometry.Parse("M 92,58 C 92,22 170,98 236,98").GetFlattenedPathGeometry();
            _pcCable = Geometry.Parse("M 532,98 C 575,98 568,125 604,125").GetFlattenedPathGeometry();
            _pcCableReverse = Geometry.Parse("M 604,125 C 568,125 575,98 532,98").GetFlattenedPathGeometry();
            _mouseCablePath = Cable(_mouseCable);
            _pcCablePath = Cable(_pcCable);

            // Soft glow behind the board
            _glow = new Ellipse
            {
                Width = 360, Height = 200, Opacity = 0,
                Fill = new RadialGradientBrush(Color.FromArgb(0x70, _accent.Color.R, _accent.Color.G, _accent.Color.B), Colors.Transparent)
            };
            Place(_glow, 205, -5);
            _canvas.Children.Insert(0, _glow);

            DrawMouse(out _mouseLeftButton);
            if (kind == BoardKind.ArduinoLeonardo)
                DrawLeonardo(out _ledPower, out _ledRx, out _ledTx, out _ledStatus);
            else
                DrawRp2350(out _ledPower, out _ledRx, out _ledTx, out _ledStatus, out _bootButton);
            DrawLaptop(out _screenBar);

            // Badge (REC / ✓ / ✕) above the board
            _badgeDot = new Ellipse { Width = 8, Height = 8, Fill = new SolidColorBrush(Red), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            _badgeText = new TextBlock { FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
            var badgeRow = new StackPanel { Orientation = Orientation.Horizontal };
            badgeRow.Children.Add(_badgeDot);
            badgeRow.Children.Add(_badgeText);
            _badge = new Border
            {
                CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 3, 10, 3), Child = badgeRow,
                Opacity = 0, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, 1)
            };
            Place(_badge, 352, 4);
            _canvas.Children.Add(_badge);

            // Packets for continuous flow (upload / download)
            for (int i = 0; i < 5; i++)
            {
                var p = Packet();
                p.Opacity = 0;
                _flowPackets.Add(p);
                _canvas.Children.Add(p);
            }

            // Caption
            _title.FontSize = 14;
            _title.FontWeight = FontWeights.SemiBold;
            _title.TextAlignment = TextAlignment.Center;
            _title.Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xEE, 0xF1));
            _subtitle.FontSize = 12;
            _subtitle.TextAlignment = TextAlignment.Center;
            _subtitle.TextWrapping = TextWrapping.Wrap;
            _subtitle.Margin = new Thickness(20, 2, 20, 0);
            _subtitle.Foreground = new SolidColorBrush(Color.FromRgb(0x8D, 0x99, 0xA3));

            var stack = new StackPanel();
            stack.Children.Add(new Viewbox { Child = _canvas, Stretch = Stretch.Uniform, MaxHeight = 210, StretchDirection = StretchDirection.Both });
            stack.Children.Add(_title);
            stack.Children.Add(_subtitle);
            Child = stack;

            IsVisibleChanged += (_, _) =>
            {
                _shown = IsVisible;
                ApplyState();
            };
            ThemeManager.ThemeChanged += OnThemeChanged;
            Unloaded += (_, _) => { if (!IsVisible) StopAll(); };

            SetState(BoardState.Idle, "", "");
        }

        private void OnThemeChanged(object? sender, Color c) => Dispatcher.BeginInvoke(() =>
        {
            _accent.Color = c;
            _glow.Fill = new RadialGradientBrush(Color.FromArgb(0x70, c.R, c.G, c.B), Colors.Transparent);
            // Glows drawn in the accent colour (packets, the BOOT ring) follow the new theme too
            foreach (UIElement child in _canvas.Children)
                if (child is Shape { Stroke: var stroke } shape && ReferenceEquals(stroke, _accent))
                {
                    if (shape.Effect is DropShadowEffect fx) fx.Color = c;
                    if (shape is Rectangle) shape.Fill = new SolidColorBrush(Color.FromArgb(0x30, c.R, c.G, c.B));
                }
            ApplyState();
        });

        #region Public API

        /// <summary>Shows a state with a caption under the picture.</summary>
        public void SetState(BoardState state, string title, string subtitle = "")
        {
            _title.Text = title;
            _subtitle.Text = subtitle;
            _subtitle.Visibility = string.IsNullOrEmpty(subtitle) ? Visibility.Collapsed : Visibility.Visible;
            if (state == _state && _applied) return;
            _state = state;
            ApplyState();
        }

        /// <summary>Changes the caption only.</summary>
        public void SetCaption(string title, string subtitle = "")
        {
            _title.Text = title;
            _subtitle.Text = subtitle;
            _subtitle.Visibility = string.IsNullOrEmpty(subtitle) ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>One report from the mouse: a packet travels mouse → board → PC and the board's LEDs blink.</summary>
        public void Pulse(bool click = false)
        {
            if (!_shown) return;
            var now = DateTime.UtcNow;
            if ((now - _lastPulse).TotalMilliseconds < 90) return;
            _lastPulse = now;

            var packet = Packet();
            _canvas.Children.Add(packet);
            _pulsePackets.Add(packet);
            Blink(_ledRx);
            Travel(packet, _mouseCable, 0.32, () =>
            {
                if (!_pulsePackets.Contains(packet)) return;
                Blink(_ledTx);
                Travel(packet, _pcCable, 0.3, () => { _canvas.Children.Remove(packet); _pulsePackets.Remove(packet); });
            });
            if (click) Blink(_mouseLeftButton, 0.9);
        }

        #endregion

        #region State

        private bool _applied;

        private void ApplyState()
        {
            _applied = true;
            StopAll();
            if (!_shown) return;

            bool connected = _state is not (BoardState.Idle or BoardState.Waiting or BoardState.WaitingBoot or BoardState.Error);
            // The mouse cable only lights up while the mouse's data matters (not while building or flashing)
            _mouseCablePath.Stroke = _state is BoardState.Live or BoardState.Recording or BoardState.Done ? Dim(_accent.Color, 0x90) : _cableBrush;
            _pcCablePath.Stroke = connected || _state == BoardState.WaitingBoot ? Dim(_accent.Color, 0x90) : _cableBrush;

            SetLed(_ledPower, _state is BoardState.Idle or BoardState.Error ? Dim(Green, 0x40) : new SolidColorBrush(Green), glow: _state != BoardState.Idle);
            // RX / TX are lit but faint; Blink and Breathe flash them up to full
            SetLed(_ledRx, new SolidColorBrush(Amber), true);
            SetLed(_ledTx, new SolidColorBrush(Amber), true);
            _ledRx.Opacity = _ledTx.Opacity = 0.22;
            SetLed(_ledStatus, _kind == BoardKind.Rp2350 && connected ? new SolidColorBrush(_accent.Color) : Dim(Amber, 0x30), _kind == BoardKind.Rp2350 && connected);

            switch (_state)
            {
                case BoardState.Waiting:
                    Breathe(_glow, 0.05, 0.35, 1.6);
                    break;
                case BoardState.WaitingBoot:
                    Breathe(_glow, 0.05, 0.3, 1.6);
                    if (_bootButton != null) Breathe(_bootButton, 0.15, 1, 0.7);
                    break;
                case BoardState.Live:
                    _glow.Opacity = 0.25;
                    break;
                case BoardState.Recording:
                    Breathe(_glow, 0.3, 0.6, 0.9);
                    ShowBadge("REC", Color.FromArgb(0xE6, 0x2A, 0x10, 0x14), Red, dot: true);
                    Breathe(_badgeDot, 0.2, 1, 0.5);
                    break;
                case BoardState.Building:
                    Breathe(_glow, 0.05, 0.2, 1.4);
                    _screenBar.Opacity = 1;
                    Animate(_screenBar.RenderTransform, TranslateTransform.XProperty, new DoubleAnimation(-30, 70, TimeSpan.FromSeconds(1.1))
                    { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }, AutoReverse = true });
                    break;
                case BoardState.Uploading:
                case BoardState.Downloading:
                    Breathe(_glow, 0.2, 0.55, 0.8);
                    StartFlow(_state == BoardState.Uploading ? _pcCableReverse : _pcCable);
                    Breathe(_state == BoardState.Uploading ? _ledRx : _ledTx, 0.22, 1, 0.18);
                    break;
                case BoardState.Done:
                    _glow.Opacity = 0.3;
                    ShowBadge("✓  DONE", Color.FromArgb(0xE6, 0x0E, 0x2A, 0x1C), Green, dot: false);
                    break;
                case BoardState.Error:
                    ShowBadge("✕  PROBLEM", Color.FromArgb(0xE6, 0x2A, 0x10, 0x14), Red, dot: false);
                    break;
            }
        }

        private void StopAll()
        {
            foreach (UIElement child in _canvas.Children)
            {
                child.BeginAnimation(OpacityProperty, null);
                if (child.RenderTransform is TranslateTransform t)
                {
                    t.BeginAnimation(TranslateTransform.XProperty, null);
                    t.BeginAnimation(TranslateTransform.YProperty, null);
                }
            }
            foreach (var p in _flowPackets) p.Opacity = 0;
            foreach (var p in _pulsePackets) _canvas.Children.Remove(p);
            _pulsePackets.Clear();
            _badgeDot.BeginAnimation(OpacityProperty, null);
            _badge.BeginAnimation(OpacityProperty, null);
            _badge.Opacity = 0;
            if (_bootButton != null) { _bootButton.BeginAnimation(OpacityProperty, null); _bootButton.Opacity = 0; }
            _glow.Opacity = 0;
            _screenBar.Opacity = 0;
            foreach (var led in new[] { _ledRx, _ledTx }) led.BeginAnimation(OpacityProperty, null);
        }

        private void StartFlow(PathGeometry path)
        {
            for (int i = 0; i < _flowPackets.Count; i++)
            {
                var p = _flowPackets[i];
                var begin = TimeSpan.FromSeconds(i * 0.16);
                p.Opacity = 1;
                var t = (TranslateTransform)p.RenderTransform;
                Animate(t, TranslateTransform.XProperty, new DoubleAnimationUsingPath
                { PathGeometry = path, Source = PathAnimationSource.X, Duration = TimeSpan.FromSeconds(0.8), BeginTime = begin, RepeatBehavior = RepeatBehavior.Forever });
                Animate(t, TranslateTransform.YProperty, new DoubleAnimationUsingPath
                { PathGeometry = path, Source = PathAnimationSource.Y, Duration = TimeSpan.FromSeconds(0.8), BeginTime = begin, RepeatBehavior = RepeatBehavior.Forever });
            }
        }

        private void ShowBadge(string text, Color background, Color dotColor, bool dot)
        {
            _badgeText.Text = text;
            _badge.Background = new SolidColorBrush(background);
            _badge.BorderBrush = new SolidColorBrush(Color.FromArgb(0x90, dotColor.R, dotColor.G, dotColor.B));
            _badge.BorderThickness = new Thickness(1);
            _badgeText.Foreground = dot ? Brushes.White : new SolidColorBrush(dotColor);
            _badgeDot.Visibility = dot ? Visibility.Visible : Visibility.Collapsed;
            _badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(_badge, 390 - _badge.DesiredSize.Width / 2);

            _badge.BeginAnimation(OpacityProperty, Fps30(new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))));
            var scale = (ScaleTransform)_badge.RenderTransform;
            var pop = Fps30(new DoubleAnimation(0.6, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = new BackEase { Amplitude = 0.5, EasingMode = EasingMode.EaseOut } });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        }

        #endregion

        #region Animation helpers

        private static T Fps30<T>(T timeline) where T : Timeline
        {
            Timeline.SetDesiredFrameRate(timeline, Fps);
            return timeline;
        }

        private static void Animate(Animatable target, DependencyProperty property, AnimationTimeline animation) =>
            target.BeginAnimation(property, Fps30(animation));

        private static void Breathe(UIElement element, double from, double to, double seconds) =>
            element.BeginAnimation(OpacityProperty, Fps30(new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } }));

        private static void Blink(UIElement element, double peak = 1)
        {
            element.BeginAnimation(OpacityProperty, Fps30(new DoubleAnimation(peak, element is Ellipse ? 0.22 : 0, TimeSpan.FromMilliseconds(260))));
        }

        private void Travel(Ellipse packet, PathGeometry path, double seconds, Action done)
        {
            var t = (TranslateTransform)packet.RenderTransform;
            var x = Fps30(new DoubleAnimationUsingPath { PathGeometry = path, Source = PathAnimationSource.X, Duration = TimeSpan.FromSeconds(seconds) });
            var y = Fps30(new DoubleAnimationUsingPath { PathGeometry = path, Source = PathAnimationSource.Y, Duration = TimeSpan.FromSeconds(seconds) });
            x.Completed += (_, _) => done();
            t.BeginAnimation(TranslateTransform.XProperty, x);
            t.BeginAnimation(TranslateTransform.YProperty, y);
        }

        #endregion

        #region Drawing

        private static SolidColorBrush Dim(Color c, byte alpha) => new(Color.FromArgb(alpha, c.R, c.G, c.B));

        private void Place(UIElement e, double x, double y)
        {
            Canvas.SetLeft(e, x);
            Canvas.SetTop(e, y);
        }

        private Path Cable(PathGeometry geometry)
        {
            var under = new Path { Data = geometry, Stroke = new SolidColorBrush(Color.FromRgb(0x08, 0x0A, 0x0C)), StrokeThickness = 9, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            var path = new Path { Data = geometry, Stroke = _cableBrush, StrokeThickness = 4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            _canvas.Children.Add(under);
            _canvas.Children.Add(path);
            return path;
        }

        private Ellipse Packet()
        {
            var e = new Ellipse
            {
                Width = 10, Height = 10, Fill = Brushes.White, Stroke = _accent, StrokeThickness = 2.5,
                Effect = new DropShadowEffect { Color = _accent.Color, BlurRadius = 12, ShadowDepth = 0, Opacity = 0.9 },
                RenderTransform = new TranslateTransform(-100, -100)
            };
            Place(e, -5, -5);
            return e;
        }

        private Ellipse Led(double x, double y, Color color, double size = 7)
        {
            var e = new Ellipse
            {
                Width = size, Height = size, Fill = Dim(color, 0x40),
                Effect = new DropShadowEffect { Color = color, BlurRadius = 0, ShadowDepth = 0, Opacity = 0.9 }
            };
            Place(e, x, y);
            _canvas.Children.Add(e);
            return e;
        }

        private static void SetLed(Ellipse led, Brush fill, bool glow)
        {
            led.Fill = fill;
            if (led.Effect is DropShadowEffect fx)
            {
                if (fill is SolidColorBrush b) fx.Color = Color.FromRgb(b.Color.R, b.Color.G, b.Color.B);
                fx.BlurRadius = glow ? 10 : 0;
            }
            led.Opacity = 1;
        }

        private TextBlock Label(string text, double x, double y, double size, Color color, FontWeight? weight = null)
        {
            var t = new TextBlock { Text = text, FontSize = size, Foreground = new SolidColorBrush(color), FontWeight = weight ?? FontWeights.SemiBold, FontFamily = new FontFamily("Segoe UI") };
            Place(t, x, y);
            _canvas.Children.Add(t);
            return t;
        }

        private Rectangle Rect(double x, double y, double w, double h, Color fill, double radius = 0, Color? stroke = null, double strokeWidth = 1)
        {
            var r = new Rectangle { Width = w, Height = h, RadiusX = radius, RadiusY = radius, Fill = new SolidColorBrush(fill) };
            if (stroke is Color s) { r.Stroke = new SolidColorBrush(s); r.StrokeThickness = strokeWidth; }
            Place(r, x, y);
            _canvas.Children.Add(r);
            return r;
        }

        private void PinRow(double x, double y, int count, double pitch, Color pin)
        {
            Rect(x - 3, y - 3, count * pitch + 2, 10, Color.FromRgb(0x14, 0x16, 0x18), 2);
            for (int i = 0; i < count; i++) Rect(x + i * pitch, y, 4, 4, pin, 1);
        }

        private void Chip(double x, double y, double size, string label, double fontSize)
        {
            var pin = Color.FromRgb(0x9A, 0xA4, 0xAB);
            int pins = (int)(size / 7);
            for (int i = 0; i < pins; i++)
            {
                double o = 5 + i * (size - 10) / Math.Max(1, pins - 1) - 1;
                Rect(x + o, y - 4, 2.5, 4, pin);
                Rect(x + o, y + size, 2.5, 4, pin);
                Rect(x - 4, y + o, 4, 2.5, pin);
                Rect(x + size, y + o, 4, 2.5, pin);
            }
            Rect(x, y, size, size, Color.FromRgb(0x1A, 0x1D, 0x20), 2, Color.FromRgb(0x2C, 0x31, 0x35));
            var dot = new Ellipse { Width = 4, Height = 4, Fill = new SolidColorBrush(Color.FromRgb(0x33, 0x38, 0x3C)) };
            Place(dot, x + 4, y + 4);
            _canvas.Children.Add(dot);
            var t = new TextBlock { Text = label, FontSize = fontSize, Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x94, 0x9B)), FontFamily = new FontFamily("Consolas"), Width = size, TextAlignment = TextAlignment.Center };
            Place(t, x, y + size / 2 - fontSize * 0.7);
            _canvas.Children.Add(t);
        }

        private void UsbASocket(double x, double y, bool vertical = false)
        {
            Rect(x, y, 34, 40, Color.FromRgb(0xB8, 0xC0, 0xC6), 2, Color.FromRgb(0x7E, 0x88, 0x8F));
            Rect(x + 4, y + 5, 26, 30, Color.FromRgb(0x20, 0x24, 0x27), 1);
            Rect(x + 8, y + 9, 10, 22, Color.FromRgb(0x2F, 0x55, 0xC8), 1);   // the blue tongue
        }

        private void DrawMouse(out Path leftButton)
        {
            var body = new Path
            {
                Data = Geometry.Parse("M 62,84 C 62,52 122,52 122,84 L 122,128 C 122,164 62,164 62,128 Z"),
                Fill = new LinearGradientBrush(Color.FromRgb(0x2C, 0x34, 0x3A), Color.FromRgb(0x17, 0x1C, 0x20), 90),
                Stroke = new SolidColorBrush(Color.FromRgb(0x3A, 0x45, 0x4C)), StrokeThickness = 1.5
            };
            _canvas.Children.Add(body);
            leftButton = new Path
            {
                Data = Geometry.Parse("M 63.5,84 C 63.5,60 90,58 90,58 L 90,98 L 63.5,98 Z"),
                Fill = _accent, Opacity = 0
            };
            _canvas.Children.Add(leftButton);
            var split = new Path { Data = Geometry.Parse("M 92,58 L 92,98 M 63,98 L 121,98"), Stroke = new SolidColorBrush(Color.FromRgb(0x0C, 0x0F, 0x11)), StrokeThickness = 1.5 };
            _canvas.Children.Add(split);
            Rect(88, 70, 8, 16, Color.FromRgb(0x4A, 0x55, 0x5C), 4, Color.FromRgb(0x0C, 0x0F, 0x11));
            Label("YOUR MOUSE", 58, 168, 9, Color.FromRgb(0x6F, 0x7B, 0x84));
        }

        private void DrawLeonardo(out Ellipse power, out Ellipse rx, out Ellipse tx, out Ellipse status)
        {
            var pin = Color.FromRgb(0xC9, 0xA4, 0x4C);
            // Arduino Leonardo underneath (its edge shows past the shield)
            Rect(262, 40, 268, 124, Color.FromRgb(0x00, 0x7C, 0x85), 8, Color.FromRgb(0x00, 0x96, 0xA0), 1.5);
            Rect(522, 86, 16, 24, Color.FromRgb(0xB8, 0xC0, 0xC6), 3, Color.FromRgb(0x7E, 0x88, 0x8F));   // micro USB to the PC
            Label("LEONARDO", 446, 150, 8, Color.FromRgb(0xBF, 0xEF, 0xF2));
            // USB Host Shield on top
            Rect(248, 28, 262, 118, Color.FromRgb(0x17, 0x33, 0x7A), 7, Color.FromRgb(0x2B, 0x4F, 0xA8), 1.5);
            for (int i = 0; i < 4; i++)
                Rect(330 + i * 34, 112, 24, 1.5, Color.FromRgb(0x2B, 0x4F, 0xA8));   // traces
            PinRow(300, 34, 18, 10, pin);
            PinRow(320, 134, 15, 10, pin);
            UsbASocket(226, 78);
            Chip(312, 66, 36, "MAX3421", 7);
            Chip(392, 70, 30, "32U4", 7);
            Rect(440, 60, 16, 9, Color.FromRgb(0xC8, 0xCE, 0xD2), 2);   // crystal
            Label("USB HOST SHIELD", 300, 50, 8, Color.FromRgb(0xA9, 0xC2, 0xF5));

            power = Led(470, 84, Green);
            Label("ON", 468, 94, 7, Color.FromRgb(0xA9, 0xC2, 0xF5));
            status = Led(488, 84, Amber);
            Label("L", 489, 94, 7, Color.FromRgb(0xA9, 0xC2, 0xF5));
            rx = Led(470, 108, Amber);
            Label("RX", 468, 118, 7, Color.FromRgb(0xA9, 0xC2, 0xF5));
            tx = Led(488, 108, Amber);
            Label("TX", 487, 118, 7, Color.FromRgb(0xA9, 0xC2, 0xF5));
        }

        private void DrawRp2350(out Ellipse power, out Ellipse rx, out Ellipse tx, out Ellipse status, out FrameworkElement boot)
        {
            var gold = Color.FromRgb(0xC9, 0xA4, 0x4C);
            Rect(256, 54, 270, 90, Color.FromRgb(0x14, 0x17, 0x1A), 12, Color.FromRgb(0x33, 0x39, 0x3E), 1.5);
            // castellated edge pads
            for (int i = 0; i < 12; i++)
            {
                Rect(300 + i * 16, 54, 7, 5, gold, 1);
                Rect(300 + i * 16, 139, 7, 5, gold, 1);
            }
            UsbASocket(230, 78);
            // USB-C to the PC
            Rect(516, 87, 18, 22, Color.FromRgb(0xB8, 0xC0, 0xC6), 7, Color.FromRgb(0x7E, 0x88, 0x8F));
            Rect(521, 92, 8, 12, Color.FromRgb(0x20, 0x24, 0x27), 3);
            Chip(346, 74, 46, "RP2350", 9);
            Rect(412, 76, 22, 16, Color.FromRgb(0x22, 0x26, 0x29), 2, Color.FromRgb(0x30, 0x35, 0x39));   // flash
            Rect(412, 98, 12, 8, Color.FromRgb(0xC8, 0xCE, 0xD2), 2);   // crystal

            // Glowing ring around BOOT, shown while waiting for BOOT mode
            var halo = new Rectangle
            {
                Width = 32, Height = 22, RadiusX = 6, RadiusY = 6, StrokeThickness = 2, Stroke = _accent,
                Fill = new SolidColorBrush(Color.FromArgb(0x30, _accent.Color.R, _accent.Color.G, _accent.Color.B)),
                Effect = new DropShadowEffect { Color = _accent.Color, BlurRadius = 14, ShadowDepth = 0, Opacity = 1 },
                Opacity = 0
            };
            Place(halo, 447, 108);
            _canvas.Children.Add(halo);

            var bootGroup = new Canvas();
            var button = new Rectangle { Width = 22, Height = 14, RadiusX = 3, RadiusY = 3, Fill = new SolidColorBrush(Color.FromRgb(0xD7, 0xDC, 0xDF)), Stroke = new SolidColorBrush(Color.FromRgb(0x8E, 0x97, 0x9D)) };
            bootGroup.Children.Add(button);
            var bootLabel = new TextBlock { Text = "BOOT", FontSize = 7, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(0xC3, 0xCD, 0xD3)) };
            Canvas.SetTop(bootLabel, 15);
            Canvas.SetLeft(bootLabel, 0);
            bootGroup.Children.Add(bootLabel);
            Place(bootGroup, 452, 112);
            _canvas.Children.Add(bootGroup);
            boot = halo;

            power = Led(458, 70, Green);
            status = Led(478, 68, Amber, 10);   // the RGB LED
            Label("RGB", 476, 80, 7, Color.FromRgb(0x8D, 0x99, 0xA3));
            rx = Led(498, 70, Amber);
            tx = Led(498, 84, Amber);
            Label("RP2350-USB-A", 290, 118, 8, Color.FromRgb(0x8D, 0x99, 0xA3));
        }

        private void DrawLaptop(out Rectangle bar)
        {
            // screen
            Rect(612, 34, 124, 84, Color.FromRgb(0x24, 0x2B, 0x30), 6, Color.FromRgb(0x3A, 0x45, 0x4C), 1.5);
            Rect(618, 40, 112, 72, Color.FromRgb(0x0B, 0x0E, 0x10), 3);
            // Whales logo on the screen
            var logo = new Canvas { Width = 24, Height = 24 };
            logo.Children.Add(new Path { Data = (Geometry)Application.Current.TryFindResource("Logo.Lines") ?? Geometry.Empty, Stroke = _accent, StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            logo.Children.Add(new Path { Data = (Geometry)Application.Current.TryFindResource("Logo.Tail") ?? Geometry.Empty, Fill = _accent });
            var box = new Viewbox { Width = 34, Height = 34, Child = logo };
            Place(box, 657, 50);
            _canvas.Children.Add(box);
            Label("WHALES", 656, 88, 8, Color.FromRgb(0xC3, 0xCD, 0xD3), FontWeights.Bold);
            // progress shimmer for "building"
            var track = new Canvas { Width = 80, Height = 3, ClipToBounds = true };
            bar = new Rectangle { Width = 30, Height = 3, RadiusX = 1.5, RadiusY = 1.5, Fill = _accent, Opacity = 0, RenderTransform = new TranslateTransform() };
            track.Children.Add(bar);
            Place(track, 634, 102);
            _canvas.Children.Add(track);
            // base
            var bottom = new Path { Data = Geometry.Parse("M 600,120 L 748,120 L 742,130 L 606,130 Z"), Fill = new SolidColorBrush(Color.FromRgb(0x2C, 0x34, 0x3A)), Stroke = new SolidColorBrush(Color.FromRgb(0x3A, 0x45, 0x4C)) };
            _canvas.Children.Add(bottom);
            Label("YOUR PC", 652, 168, 9, Color.FromRgb(0x6F, 0x7B, 0x84));
        }

        #endregion
    }
}
