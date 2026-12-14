using Whales2.AILogic;
using Whales2.Class;
using Whales2.Theme;
using Class;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;

namespace Visuality
{
    public partial class FOV : Window
    {
        // Windows API for forcing window position
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        private bool _isInitialized = false;

        // Reactive ring: colour follows the aim state (idle / tracking / locked) and pulses once on a lock.
        // The ring is in the captured picture unless StreamGuard is on, so it only changes on a state change
        // (a 120 ms colour fade, a 250 ms pulse) and never animates continuously.
        private const double ColorFadeMs = 120, PulseMs = 125, PulseScale = 1.08, MinPulseGapSeconds = 0.6;
        private enum RingTone { Idle, Tracking, Locked }

        private readonly SolidColorBrush _ringBrush = new(Colors.Red);
        private readonly ScaleTransform _ringPulse = new(1, 1);
        private readonly DispatcherTimer _stateTimer;
        private Color _idleColor = Colors.Red, _targetColor = Colors.Red;
        private RingTone _tone = RingTone.Idle;
        private long? _lastLockSerial;
        private long _lastPulse;
        private string? _trackingText, _lockedText;
        private Color _trackingColor = Colors.Orange, _lockedColor = Colors.LimeGreen;

        public FOV()
        {
            InitializeComponent();

            Circle.Stroke = RectangleShape.Stroke = _ringBrush;
            // Pulse with a render transform: Width/Height belong to the FOV size and Dynamic FOV
            Circle.RenderTransformOrigin = RectangleShape.RenderTransformOrigin = new Point(0.5, 0.5);
            Circle.RenderTransform = RectangleShape.RenderTransform = _ringPulse;

            _stateTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            _stateTimer.Tick += (_, _) => PollAimState();
            IsVisibleChanged += (_, _) =>
            {
                if (IsVisible) _stateTimer.Start();
                else
                {
                    _stateTimer.Stop();
                    ShowTone(RingTone.Idle, animate: false);
                }
            };

            // Subscribe to display changes early
            DisplayManager.DisplayChanged += OnDisplayChanged;

            //Subscribe to Exclusion (I love thick latinas btw)
            ThemeManager.ExcludeWindowFromBackground(this);

            // Subscribe to property changes
            PropertyChanger.ReceiveColor = UpdateFOVColor;
            PropertyChanger.ReceiveFOVSize = UpdateFOVSize;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            // Make window click-through
            ClickThroughOverlay.MakeClickThrough(new WindowInteropHelper(this).Handle);

            // Now that we have a window handle, position the window
            if (!_isInitialized)
            {
                _isInitialized = true;
                ForceReposition();
            }
        }

        private void OnDisplayChanged(object? sender, DisplayChangedEventArgs e)
        {

            // Update position when display changes
            Application.Current.Dispatcher.Invoke(() =>
            {
                ForceReposition();
            });
        }

        public void ForceReposition()
        {
            try
            {

                // Get window handle
                var hwnd = _isInitialized ? new WindowInteropHelper(this).Handle : IntPtr.Zero;

                // Set window state to normal first
                this.WindowState = WindowState.Normal;

                // Position window to cover the current display (accounting for DPI scaling)
                this.Left = DisplayManager.ScreenLeft / WinAPICaller.scalingFactorX;
                this.Top = DisplayManager.ScreenTop / WinAPICaller.scalingFactorY;
                this.Width = DisplayManager.ScreenWidth / WinAPICaller.scalingFactorX;
                this.Height = DisplayManager.ScreenHeight / WinAPICaller.scalingFactorY;

                // Force position with Windows API if we have a handle
                if (hwnd != IntPtr.Zero)
                {
                    SetWindowPos(hwnd, IntPtr.Zero,
                        DisplayManager.ScreenLeft,
                        DisplayManager.ScreenTop,
                        DisplayManager.ScreenWidth,
                        DisplayManager.ScreenHeight,
                        SWP_NOZORDER | SWP_NOACTIVATE);
                }

                // Maximize to cover entire display
                this.WindowState = WindowState.Maximized;

                // Center the FOV circle on the current display
                var centerX = (DisplayManager.ScreenWidth / 2.0) / WinAPICaller.scalingFactorX;
                var centerY = (DisplayManager.ScreenHeight / 2.0) / WinAPICaller.scalingFactorY;

                FOVStrictEnclosure.Margin = new Thickness(
                    centerX - 512,  // half of the ring's 1024 box (the largest FOV: the largest scan size)
                    centerY - 512,
                    0, 0);

                // Force layout update
                this.UpdateLayout();

            }
            catch (Exception ex)
            {
            }
        }

        private void UpdateFOVColor(Color newColor)
        {
            _idleColor = newColor;
            if (!_stateTimer.IsEnabled || _tone == RingTone.Idle) SetRingColor(newColor, animate: false);
        }

        private void PollAimState()
        {
            bool reactive = Dictionary.toggleState.TryGetValue("Reactive FOV Ring", out var on) && on is bool enabled && enabled;
            var (state, lockSerial) = reactive ? AimState.Read(Stopwatch.GetTimestamp()) : (AimVisualState.Idle, _lastLockSerial ?? 0);

            ShowTone(state switch
            {
                AimVisualState.Locked => RingTone.Locked,
                AimVisualState.Tracking or AimVisualState.Held => RingTone.Tracking,
                _ => RingTone.Idle
            }, animate: true);

            if (state == AimVisualState.Locked && _lastLockSerial != null && lockSerial != _lastLockSerial)
                Pulse();
            _lastLockSerial = lockSerial;
        }

        private void ShowTone(RingTone tone, bool animate)
        {
            _tone = tone;
            SetRingColor(tone switch
            {
                RingTone.Tracking => StateColor("FOV Tracking Color", ref _trackingText, ref _trackingColor),
                RingTone.Locked => StateColor("FOV Locked Color", ref _lockedText, ref _lockedColor),
                _ => _idleColor
            }, animate);
        }

        /// <summary>A colour from the settings, parsed again only when its text changed (the picker writes new text).</summary>
        private static Color StateColor(string key, ref string? cachedText, ref Color cachedColor)
        {
            string? text = Dictionary.colorState.TryGetValue(key, out var value) ? value?.ToString() : null;
            if (text == cachedText) return cachedColor;
            cachedText = text;
            try
            {
                if (text != null) cachedColor = (Color)ColorConverter.ConvertFromString(text);
            }
            catch (FormatException)
            {
                // Keep the previous colour for a broken value
            }
            return cachedColor;
        }

        private void SetRingColor(Color color, bool animate)
        {
            if (color == _targetColor) return;
            _targetColor = color;
            if (animate)
            {
                var fade = new ColorAnimation(color, TimeSpan.FromMilliseconds(ColorFadeMs));
                Timeline.SetDesiredFrameRate(fade, 30);
                _ringBrush.BeginAnimation(SolidColorBrush.ColorProperty, fade);
            }
            else
            {
                _ringBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
                _ringBrush.Color = color;
            }
        }

        private void Pulse()
        {
            long now = Stopwatch.GetTimestamp();
            if (_lastPulse != 0 && (now - _lastPulse) / (double)Stopwatch.Frequency < MinPulseGapSeconds) return;
            _lastPulse = now;

            var pulse = new DoubleAnimation(1, PulseScale, TimeSpan.FromMilliseconds(PulseMs))
            {
                AutoReverse = true,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut }
            };
            Timeline.SetDesiredFrameRate(pulse, 30);
            _ringPulse.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
            _ringPulse.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
        }


        public void UpdateFOVSize(double newdouble)
        {
            Circle.Width = Circle.Height = newdouble;
            RectangleShape.Width = RectangleShape.Height = newdouble;
        }


        protected override void OnClosed(EventArgs e)
        {
            _stateTimer.Stop();
            DisplayManager.DisplayChanged -= OnDisplayChanged;
            base.OnClosed(e);
        }
    }
}