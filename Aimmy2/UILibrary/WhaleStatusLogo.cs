using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Whales2.AILogic;

namespace Whales2.UILibrary
{
    public enum WhaleState { NoModel, Loading, LoadFailed, Ready, AimOn, Aiming, Locked, BoardMissing }

    internal static class WhaleStatusRules
    {
        /// <summary>The whale's state, in the same order of importance as the sidebar status line.</summary>
        public static WhaleState Pick(bool hasModel, bool loading, bool running, bool boardConnected, bool aimOn,
            bool aimingNow, AimVisualState aim)
        {
            if (!hasModel) return WhaleState.NoModel;
            if (!running) return loading ? WhaleState.Loading : WhaleState.LoadFailed;
            // Without a board nothing can move the mouse, whatever the aim is doing
            if (!boardConnected) return WhaleState.BoardMissing;
            if (aimOn && aim == AimVisualState.Locked) return WhaleState.Locked;
            if (aimingNow) return WhaleState.Aiming;
            return aimOn ? WhaleState.AimOn : WhaleState.Ready;
        }

        public static bool IsAimOn(WhaleState state) => state is WhaleState.AimOn or WhaleState.Aiming or WhaleState.Locked;

        /// <summary>
        /// How often the aim state is read again while it matters. Well under the shortest lock
        /// (<see cref="AimStateTracker.ReleaseSeconds"/>) and the state's <see cref="AimState.StaleSeconds"/>, so no lock is missed.
        /// </summary>
        public const int AimPollMs = 50;

        /// <summary>The aim state is read again between status updates only while aim assist is on and Whales is focused (not minimised).</summary>
        public static bool PollsAim(WhaleState state, bool windowActive, bool minimised) =>
            IsAimOn(state) && windowActive && !minimised;
    }

    /// <summary>
    /// The sidebar logo, showing what Whales is doing: dim without a model, a dash running round the ring while it
    /// loads, red when it failed, amber and slowly blinking without a board, a one-time tail swoop when aim assist
    /// turns on, ticks breathing in while aiming and a tail pulse with a small ripple on a lock.
    /// Drawn in logo units (24x24). Still unless something is happening, at most 30 frames a second, and paused
    /// while its window is minimised or not focused, because every redraw of the (layered) main window costs CPU.
    /// </summary>
    public sealed class WhaleStatusLogo : Canvas
    {
        private const double SwoopTime = 0.58, LandTime = 0.45, PulseTime = 0.5;
        private const double SpinSeconds = 1.1, BreatheSeconds = 1.4, BlinkSeconds = 1.6;
        private const double AimingInset = 0.7, LockedInset = 0.8, MinPulseGap = 0.6;
        private static readonly double[] TrailStrength = { 0.34, 0.2 };

        // Same colours as the setup overlays (StepOverlay)
        private static readonly Brush RedBrush = Frozen(Color.FromRgb(0xFF, 0x4D, 0x5E));
        private static readonly Brush AmberBrush = Frozen(Color.FromRgb(0xFF, 0xB0, 0x3B));

        private sealed class Pose
        {
            public required Path Path;
            public required ScaleTransform Scale;
            public required RotateTransform Turn;
            public required TranslateTransform Move;
        }

        private enum OneShot { None, Swoop, Pulse }

        private readonly ScaleTransform _framePulse = new(1, 1, 12, 12);
        private readonly Path _ring, _dash, _ripple;
        private readonly RotateTransform _dashTurn = new(0, 12, 12);
        private readonly ScaleTransform _rippleScale = new(1, 1, 12, 12);
        private readonly (Path Path, TranslateTransform Move, double OutX, double OutY)[] _ticks;
        private readonly Pose _tail;
        private readonly Pose[] _ghosts;
        private readonly DispatcherTimer _timer;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private WhaleState _state = WhaleState.NoModel;
        private bool _applied;
        private long? _lockSerial;
        private OneShot _effect;
        private double _effectStart, _loopStart, _lastPulse = double.NegativeInfinity;
        private Window? _host;
        private bool _paused = true;

        public WhaleState State => _state;

        public WhaleStatusLogo()
        {
            Width = 24;
            Height = 24;
            // The size of the 34 px rounded box around the 26 px logo, so the swooping tail enters from its edge
            Clip = new RectangleGeometry(new Rect(-3.7, -3.7, 31.4, 31.4), 8.3, 8.3);

            var ringShape = new EllipseGeometry(new Point(12, 12), LogoMotion.RingRadius, LogoMotion.RingRadius);
            ringShape.Freeze();

            _ripple = new Path { Data = ringShape, StrokeThickness = 1, Opacity = 0, RenderTransform = _rippleScale };
            Children.Add(_ripple);

            var frame = new Canvas { RenderTransform = _framePulse };
            Children.Add(frame);

            _ring = new Path { Data = ringShape, StrokeThickness = LogoMotion.LineWidth };
            frame.Children.Add(_ring);

            double around = 2 * Math.PI * LogoMotion.RingRadius / LogoMotion.LineWidth;   // dash lengths count in line widths
            _dash = new Path
            {
                Data = ringShape, StrokeThickness = LogoMotion.LineWidth, Opacity = 0, RenderTransform = _dashTurn,
                StrokeDashArray = new DoubleCollection { around * 0.22, around * 0.78 },
                StrokeDashCap = PenLineCap.Round
            };
            frame.Children.Add(_dash);

            _ticks = LogoMotion.Ticks.Select(t =>
            {
                var move = new TranslateTransform();
                var path = new Path
                {
                    Data = new LineGeometry(new Point(t.X1, t.Y1), new Point(t.X2, t.Y2)),
                    StrokeThickness = LogoMotion.LineWidth, StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round, RenderTransform = move
                };
                frame.Children.Add(path);
                return (path, move, t.OutX, t.OutY);
            }).ToArray();

            var tailShape = TryFindResource("Logo.Tail") as Geometry ?? Geometry.Empty;
            _ghosts = new Pose[TrailStrength.Length];
            for (int i = _ghosts.Length - 1; i >= 0; i--)
            {
                _ghosts[i] = MakeTail(tailShape);
                _ghosts[i].Path.Opacity = 0;
                Children.Add(_ghosts[i].Path);
            }
            _tail = MakeTail(tailShape);
            Children.Add(_tail.Path);

            _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            _timer.Tick += (_, _) => OnFrame();

            Loaded += (_, _) => AttachHost();
            Unloaded += (_, _) => DetachHost();
            ApplyState();
        }

        /// <summary>Shows a state. <paramref name="lockSerial"/> is the aim's lock counter: a new value while Locked plays the lock pulse.</summary>
        public void SetState(WhaleState state, long lockSerial, string? toolTip = null)
        {
            ToolTip = toolTip;

            if (state != _state || !_applied)
            {
                var previous = _state;
                bool wasShown = _applied;
                _state = state;
                _applied = true;
                _loopStart = Now;

                if (wasShown && !WhaleStatusRules.IsAimOn(previous) && WhaleStatusRules.IsAimOn(state))
                    StartEffect(OneShot.Swoop);
                else if (_effect == OneShot.Swoop && !WhaleStatusRules.IsAimOn(state))
                    _effect = OneShot.None;
                ApplyState();
            }

            if (state == WhaleState.Locked && _lockSerial != null && lockSerial != _lockSerial
                && _effect != OneShot.Swoop && Now - _lastPulse >= MinPulseGap)
            {
                _lastPulse = Now;
                StartEffect(OneShot.Pulse);
                ApplyState();
            }
            _lockSerial = lockSerial;
        }

        private double Now => _clock.Elapsed.TotalSeconds;

        private void StartEffect(OneShot effect)
        {
            if (_paused) return;
            _effect = effect;
            _effectStart = Now;
        }

        #region Host window

        private void AttachHost()
        {
            DetachHost();
            _host = Window.GetWindow(this);
            if (_host != null)
            {
                _host.StateChanged += OnHostChanged;
                _host.Activated += OnHostChanged;
                _host.Deactivated += OnHostChanged;
            }
            UpdatePaused();
        }

        private void DetachHost()
        {
            if (_host != null)
            {
                _host.StateChanged -= OnHostChanged;
                _host.Activated -= OnHostChanged;
                _host.Deactivated -= OnHostChanged;
                _host = null;
            }
            _timer.Stop();
        }

        private void OnHostChanged(object? sender, EventArgs e) => UpdatePaused();

        private void UpdatePaused()
        {
            bool paused = _host == null || _host.WindowState == WindowState.Minimized || !_host.IsActive
                          || !SystemParameters.ClientAreaAnimation;
            if (paused == _paused) return;
            _paused = paused;
            if (paused) _effect = OneShot.None;
            _loopStart = Now;
            ApplyState();
        }

        #endregion

        #region Drawing

        /// <summary>Puts the state's still picture up, then starts the frame timer only if something should move.</summary>
        private void ApplyState()
        {
            Opacity = 1;
            _ring.Opacity = 1;
            _ring.StrokeDashArray = null;
            _dash.Opacity = 0;
            _ripple.Opacity = 0;
            _framePulse.ScaleX = _framePulse.ScaleY = 1;
            SetPose(_tail, LogoMotion.TailPose.Rest);
            _tail.Path.Opacity = 1;
            foreach (var ghost in _ghosts) ghost.Path.Opacity = 0;
            SetTicks(0, 1);

            switch (_state)
            {
                case WhaleState.NoModel:
                    SetColour(TryFindResource("UI.TextDim") as Brush ?? Brushes.Gray);
                    Opacity = 0.75;
                    break;
                case WhaleState.Loading:
                    SetColour(null);
                    _ring.Opacity = 0.35;
                    _dash.Opacity = 1;
                    break;
                case WhaleState.LoadFailed:
                    // A broken ring, so it reads as a problem even when the theme colour is red too
                    SetColour(RedBrush);
                    _ring.StrokeDashArray = new DoubleCollection { 2.4, 1.4 };
                    _tail.Path.Opacity = 0.6;
                    break;
                case WhaleState.BoardMissing:
                    SetColour(AmberBrush);
                    break;
                case WhaleState.Aiming:
                    SetColour(null);
                    SetTicks(AimingInset / 2, 1);
                    break;
                case WhaleState.Locked:
                    SetColour(null);
                    SetTicks(LockedInset, 1);
                    break;
                default:
                    SetColour(null);
                    break;
            }

            if (_effect != OneShot.None || IsLooping) OnFrame();
            else _timer.Stop();
        }

        private bool IsLooping => !_paused && _state is WhaleState.Loading or WhaleState.Aiming or WhaleState.BoardMissing;

        private void OnFrame()
        {
            double now = Now;
            double loop = now - _loopStart;
            bool moving = IsLooping;

            if (moving)
            {
                switch (_state)
                {
                    case WhaleState.Loading:
                        _dashTurn.Angle = loop / SpinSeconds * 360 % 360;
                        break;
                    case WhaleState.Aiming:
                        SetTicks(AimingInset * (0.5 - 0.5 * Math.Cos(2 * Math.PI * loop / BreatheSeconds)), 1);
                        break;
                    case WhaleState.BoardMissing:
                        Opacity = 0.35 + 0.65 * (0.5 + 0.5 * Math.Cos(2 * Math.PI * loop / BlinkSeconds));
                        break;
                }
            }

            if (_effect == OneShot.Swoop) moving |= StepSwoop(now - _effectStart);
            else if (_effect == OneShot.Pulse) moving |= StepPulse(now - _effectStart);

            if (!moving)
            {
                _timer.Stop();
                return;
            }

            // One-off effects and the spinner run at 30 fps; the slow breathing and blinking need less
            var interval = TimeSpan.FromMilliseconds(_effect != OneShot.None || _state == WhaleState.Loading ? 33 : 66);
            if (_timer.Interval != interval) _timer.Interval = interval;
            if (!_timer.IsEnabled) _timer.Start();
        }

        /// <summary>The splash's tail swoop and landing, shrunk to the logo. False once it has finished.</summary>
        private bool StepSwoop(double t)
        {
            for (int i = 0; i < _ghosts.Length; i++)
            {
                double u = Math.Clamp((t - 0.032 * (i + 1)) / SwoopTime, 0, 1);
                double fade = t < SwoopTime ? 1 : Math.Clamp(1 - (t - SwoopTime) / 0.08, 0, 1);
                SetPose(_ghosts[i], LogoMotion.Swoop(u));
                _ghosts[i].Path.Opacity = u <= 0 ? 0 : TrailStrength[i] * fade * LogoMotion.SwoopFade(u);
            }

            if (t < SwoopTime)
            {
                double u = t / SwoopTime;
                SetPose(_tail, LogoMotion.Swoop(u));
                _tail.Path.Opacity = LogoMotion.SwoopFade(u);
                return true;
            }

            double since = t - SwoopTime;
            _tail.Path.Opacity = 1;
            if (since < LandTime)
            {
                SetPose(_tail, LogoMotion.Landing(since));
                _framePulse.ScaleX = _framePulse.ScaleY = LogoMotion.LandingPulse(since);
                return true;
            }

            SetPose(_tail, LogoMotion.TailPose.Rest);
            _framePulse.ScaleX = _framePulse.ScaleY = 1;
            foreach (var ghost in _ghosts) ghost.Path.Opacity = 0;
            _effect = OneShot.None;
            return false;
        }

        /// <summary>Lock: the tail swells and settles while a ripple spreads from the ring. False once it has finished.</summary>
        private bool StepPulse(double t)
        {
            if (t < PulseTime)
            {
                double swell = 1 + 0.12 * Math.Sin(Math.PI * Math.Clamp(t / 0.3, 0, 1));
                _tail.Scale.ScaleX = _tail.Scale.ScaleY = swell;
                double spread = t / PulseTime;
                _rippleScale.ScaleX = _rippleScale.ScaleY = 1 + 0.5 * LogoMotion.EaseOut(spread);
                _ripple.Opacity = 0.8 * (1 - spread);
                return true;
            }

            _tail.Scale.ScaleX = _tail.Scale.ScaleY = 1;
            _ripple.Opacity = 0;
            _effect = OneShot.None;
            return false;
        }

        private void SetTicks(double inset, double opacity)
        {
            foreach (var (path, move, outX, outY) in _ticks)
            {
                move.X = -outX * inset;
                move.Y = -outY * inset;
                path.Opacity = opacity;
            }
        }

        /// <summary>Paints everything in a fixed colour, or in the theme colour (followed live) when null.</summary>
        private void SetColour(Brush? brush)
        {
            foreach (var shape in _ticks.Select(t => t.Path).Append(_ring).Append(_dash).Append(_ripple))
            {
                if (brush != null) shape.Stroke = brush;
                else shape.SetResourceReference(Shape.StrokeProperty, "ThemeColor");
            }
            foreach (var pose in _ghosts.Append(_tail))
            {
                if (brush != null) pose.Path.Fill = brush;
                else pose.Path.SetResourceReference(Shape.FillProperty, "ThemeColor");
            }
        }

        private static Pose MakeTail(Geometry shape)
        {
            var scale = new ScaleTransform(1, 1, 12, 12);
            var turn = new RotateTransform(0, 12, 12);
            var move = new TranslateTransform();
            var transform = new TransformGroup();
            transform.Children.Add(scale);
            transform.Children.Add(turn);
            transform.Children.Add(move);
            return new Pose { Path = new Path { Data = shape, RenderTransform = transform }, Scale = scale, Turn = turn, Move = move };
        }

        private static void SetPose(Pose pose, LogoMotion.TailPose tail)
        {
            pose.Move.X = tail.X;
            pose.Move.Y = tail.Y;
            pose.Turn.Angle = tail.Angle;
            pose.Scale.ScaleX = tail.ScaleX;
            pose.Scale.ScaleY = tail.ScaleY;
        }

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        #endregion
    }
}
