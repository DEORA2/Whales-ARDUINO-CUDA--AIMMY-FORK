using Whales2.Theme;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace Whales2
{
    /// <summary>
    /// The start-up window: a transparent window where the Whales logo animates in. The crosshair ring draws itself,
    /// the ticks slide in, the whale tail swoops down from above with a motion trail and lands in the middle, and the
    /// landing throws a 360° water splash (droplets in every direction, ripple rings and a flash) before the name
    /// fades in. It then waits on the finished logo until the main window has drawn, and fades out.
    /// Everything moves from one clock in <see cref="OnFrame"/>, in the user's theme colour.
    /// </summary>
    public partial class StartupWindow : Window
    {
        // Timeline, in seconds
        private const double RingTime = 0.5;
        private const double TicksStart = 0.22, TickGap = 0.06, TickTime = 0.28;
        private const double SwoopStart = 0.28, Impact = 0.86;
        private const double WordStart = 1.05, WordTime = 0.45;
        private const double IntroEnd = 1.95;

        // The logo is drawn on a 24x24 grid (Visuality/Resources.xaml: Logo.Lines, Logo.Tail); one unit is this many px
        private const double Unit = 9;
        private const double RingRadius = 8.2, LineWidth = 1.8;
        private static readonly Point Center = new(260, 236);   // where the crosshair centre (12,12) sits
        private static readonly double[] TrailStrength = { 0.34, 0.2, 0.1 };

        private readonly Stopwatch _clock = new();
        private readonly TaskCompletionSource _intro = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _closing, _rendering;

        private readonly Color _accent, _water;
        private Ellipse _glow = null!, _flash = null!;
        private ScaleTransform _flashScale = null!;
        private readonly (Ellipse ring, ScaleTransform scale)[] _ripples = new (Ellipse, ScaleTransform)[2];
        private Path _ring = null!;
        private double _ringDash;
        private readonly (Path path, TranslateTransform move, Vector outward)[] _ticks = new (Path, TranslateTransform, Vector)[4];
        private ScaleTransform _pulse = null!;
        private Pose _tail = null!;
        private readonly Pose[] _ghosts = new Pose[3];
        private readonly List<Droplet> _drops = new();
        private StackPanel _word = null!;
        private TranslateTransform _wordMove = null!;

        /// <summary>A tail shape and its transforms (scale about the middle, turn, move), in logo units.</summary>
        private sealed class Pose
        {
            public required Path Path;
            public required ScaleTransform Scale;
            public required RotateTransform Turn;
            public required TranslateTransform Move;
        }

        private sealed class Droplet
        {
            public required Path Shape;
            public required TranslateTransform Move;
            public required RotateTransform Turn;
            public required ScaleTransform Stretch;
            public double Angle, Speed, Size, Life, Delay;
        }

        public StartupWindow()
        {
            InitializeComponent();
            // Stays see-through: the app's background image (Settings) is never painted onto this window
            ThemeManager.ExcludeWindowFromBackground(this);
            _accent = ThemeManager.ThemeColor;
            _water = Blend(_accent, Colors.White, 0.55);
            BuildScene();
        }

        /// <summary>Starts the animation; finishes when the logo has landed and the name is in (about 2 s).</summary>
        public async Task PlayIntroAsync()
        {
            _clock.Restart();
            _rendering = true;
            CompositionTarget.Rendering += OnRendering;
            // Never hold the app up if frames stop coming (e.g. the window couldn't be shown)
            await Task.WhenAny(_intro.Task, Task.Delay(TimeSpan.FromSeconds(IntroEnd + 2)));
        }

        /// <summary>Fades the window out and closes it. Safe to call more than once.</summary>
        public void FadeOutAndClose()
        {
            if (_closing) return;
            _closing = true;
            var fade = new DoubleAnimation(Root.Opacity, 0, TimeSpan.FromMilliseconds(280)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } };
            var grow = new DoubleAnimation(1, 1.05, TimeSpan.FromMilliseconds(280)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } };
            fade.Completed += (_, _) => Close();
            Root.BeginAnimation(OpacityProperty, fade);
            RootScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            RootScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        }

        protected override void OnClosed(EventArgs e)
        {
            StopRendering();
            _intro.TrySetResult();
            base.OnClosed(e);
        }

        private void StopRendering()
        {
            if (!_rendering) return;
            _rendering = false;
            CompositionTarget.Rendering -= OnRendering;
        }

        private void OnRendering(object? sender, EventArgs e)
        {
            try
            {
                OnFrame(_clock.Elapsed.TotalSeconds);
            }
            catch
            {
                // A drawing problem must never stop Whales from starting
                StopRendering();
                _intro.TrySetResult();
            }
        }

        #region Scene

        private void BuildScene()
        {
            var accent = new SolidColorBrush(_accent);
            accent.Freeze();

            // Soft glow behind the logo
            _glow = new Ellipse
            {
                Width = 360, Height = 360, Opacity = 0,
                Fill = new RadialGradientBrush(Color.FromArgb(0x70, _accent.R, _accent.G, _accent.B), Color.FromArgb(0, _accent.R, _accent.G, _accent.B))
            };
            Place(_glow, Center, 360, 360);

            // Ripple rings and the flash of the splash
            for (int i = 0; i < _ripples.Length; i++)
            {
                var scale = new ScaleTransform(0, 0);
                var ring = new Ellipse
                {
                    Width = 440, Height = 440, Opacity = 0, Stroke = new SolidColorBrush(_water),
                    RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = scale
                };
                Place(ring, Center, 440, 440);
                _ripples[i] = (ring, scale);
            }
            _flashScale = new ScaleTransform(0, 0);
            _flash = new Ellipse
            {
                Width = 200, Height = 200, Opacity = 0, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = _flashScale,
                Fill = new RadialGradientBrush(Color.FromArgb(0xE0, 255, 255, 255), Color.FromArgb(0, _water.R, _water.G, _water.B))
            };
            Place(_flash, Center, 200, 200);

            // Droplets, thrown all the way round
            var drops = new Canvas { Effect = new DropShadowEffect { Color = _accent, BlurRadius = 8, ShadowDepth = 0, Opacity = 0.8 } };
            Stage.Children.Add(drops);
            var rng = new Random(7);   // the same splash every time
            const int count = 44;
            var white = new SolidColorBrush(Color.FromArgb(0xF0, 255, 255, 255));
            var water = new SolidColorBrush(_water);
            white.Freeze();
            water.Freeze();
            for (int i = 0; i < count; i++)
            {
                bool spray = i % 4 == 3;   // finer, faster spray between the main drops
                var drop = new Droplet
                {
                    Shape = null!, Move = new TranslateTransform(), Turn = new RotateTransform(), Stretch = new ScaleTransform(),
                    Angle = i * 2 * Math.PI / count + (rng.NextDouble() - 0.5) * 0.14,
                    Speed = spray ? 620 + rng.NextDouble() * 220 : 330 + rng.NextDouble() * 300,
                    Size = spray ? 1.3 + rng.NextDouble() * 0.8 : 2.2 + rng.NextDouble() * 2.2,
                    Life = 0.75 + rng.NextDouble() * 0.35,
                    Delay = i % 2 == 1 ? 0.035 : 0
                };
                var transform = new TransformGroup();
                transform.Children.Add(drop.Stretch);
                transform.Children.Add(drop.Turn);
                transform.Children.Add(drop.Move);
                drop.Shape = new Path
                {
                    Data = new EllipseGeometry(new Point(0, 0), drop.Size, drop.Size),
                    Fill = rng.NextDouble() < 0.3 ? white : water, Opacity = 0, RenderTransform = transform
                };
                drops.Children.Add(drop.Shape);
                _drops.Add(drop);
            }

            // The logo, in logo units: scaled and moved so (12,12) lands on Center
            var logo = new Canvas
            {
                Effect = new DropShadowEffect { Color = _accent, BlurRadius = 18, ShadowDepth = 0, Opacity = 0.55 },
                RenderTransform = new TransformGroup
                {
                    Children = { new ScaleTransform(Unit, Unit), new TranslateTransform(Center.X - 12 * Unit, Center.Y - 12 * Unit) }
                }
            };
            Stage.Children.Add(logo);

            // Ring and ticks pulse together when the tail lands
            _pulse = new ScaleTransform(1, 1, 12, 12);
            var frame = new Canvas { RenderTransform = _pulse };
            logo.Children.Add(frame);

            // The ring as a path starting at the top, so it draws itself clockwise
            var circle = new PathGeometry(new[]
            {
                new PathFigure(new Point(12, 12 - RingRadius), new PathSegment[]
                {
                    new ArcSegment(new Point(12, 12 + RingRadius), new Size(RingRadius, RingRadius), 0, false, SweepDirection.Clockwise, true),
                    new ArcSegment(new Point(12, 12 - RingRadius), new Size(RingRadius, RingRadius), 0, false, SweepDirection.Clockwise, true)
                }, false)
            });
            _ringDash = 2 * Math.PI * RingRadius / LineWidth;   // dash lengths count in line widths
            _ring = new Path
            {
                Data = circle, Stroke = accent, StrokeThickness = LineWidth, StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round, StrokeDashCap = PenLineCap.Round, Opacity = 0,
                StrokeDashArray = new DoubleCollection { _ringDash, _ringDash + 2 }, StrokeDashOffset = _ringDash
            };
            frame.Children.Add(_ring);

            // Ticks: top, right, bottom, left (Logo.Lines)
            var ticks = new (Point a, Point b, Vector outward)[]
            {
                (new Point(12, 1.8), new Point(12, 5), new Vector(0, -1)),
                (new Point(19, 12), new Point(22.2, 12), new Vector(1, 0)),
                (new Point(12, 19), new Point(12, 22.2), new Vector(0, 1)),
                (new Point(1.8, 12), new Point(5, 12), new Vector(-1, 0)),
            };
            for (int i = 0; i < ticks.Length; i++)
            {
                var move = new TranslateTransform();
                var tick = new Path
                {
                    Data = new LineGeometry(ticks[i].a, ticks[i].b), Stroke = accent, StrokeThickness = LineWidth,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Opacity = 0, RenderTransform = move
                };
                frame.Children.Add(tick);
                _ticks[i] = (tick, move, ticks[i].outward);
            }

            // The tail and its motion trail
            var tailShape = (Geometry)FindResource("Logo.Tail");
            for (int i = _ghosts.Length - 1; i >= 0; i--)
            {
                _ghosts[i] = MakeTail(tailShape, accent);
                logo.Children.Add(_ghosts[i].Path);
            }
            _tail = MakeTail(tailShape, accent);
            logo.Children.Add(_tail.Path);

            // Name, under the logo
            _wordMove = new TranslateTransform(0, 12);
            _word = new StackPanel
            {
                Width = 520, Opacity = 0, RenderTransform = _wordMove,
                Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 16, ShadowDepth = 0, Opacity = 0.85 }
            };
            _word.Children.Add(new TextBlock
            {
                Text = "WHALES", FontFamily = (FontFamily)FindResource("UIHeadFont"), FontSize = 34, FontWeight = FontWeights.Bold,
                Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center
            });
            _word.Children.Add(new TextBlock
            {
                Text = "AI aim assist", FontFamily = (FontFamily)FindResource("UIFont"), FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromRgb(0xC3, 0xCD, 0xD3)), HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0)
            });
            Canvas.SetLeft(_word, 0);
            Canvas.SetTop(_word, Center.Y + 128);
            Stage.Children.Add(_word);
        }

        private static Pose MakeTail(Geometry shape, Brush fill)
        {
            var scale = new ScaleTransform(1, 1, 12, 12);
            var turn = new RotateTransform(0, 12, 12);
            var move = new TranslateTransform();
            var transform = new TransformGroup();
            transform.Children.Add(scale);
            transform.Children.Add(turn);
            transform.Children.Add(move);
            return new Pose { Path = new Path { Data = shape, Fill = fill, Opacity = 0, RenderTransform = transform }, Scale = scale, Turn = turn, Move = move };
        }

        private void Place(FrameworkElement element, Point center, double width, double height)
        {
            Canvas.SetLeft(element, center.X - width / 2);
            Canvas.SetTop(element, center.Y - height / 2);
            Stage.Children.Add(element);
        }

        #endregion

        #region Animation

        private void OnFrame(double t)
        {
            // Ring draws itself, ticks slide in
            double ring = EaseOut(Progress(t, 0, RingTime));
            _ring.Opacity = t > 0 ? 1 : 0;
            _ring.StrokeDashOffset = _ringDash * (1 - ring);
            for (int i = 0; i < _ticks.Length; i++)
            {
                double p = EaseOutBack(Progress(t, TicksStart + i * TickGap, TickTime));
                var (path, move, outward) = _ticks[i];
                path.Opacity = Math.Clamp(p * 1.4, 0, 1);
                move.X = outward.X * 2.4 * (1 - p);
                move.Y = outward.Y * 2.4 * (1 - p);
            }

            // Tail swoops down, with a trail
            SetSwoop(_tail, t, 1);
            for (int i = 0; i < _ghosts.Length; i++)
            {
                double lag = 0.032 * (i + 1);
                double strength = TrailStrength[i];
                double fade = t < Impact ? 1 : Math.Clamp(1 - (t - Impact) / 0.08, 0, 1);
                SetSwoop(_ghosts[i], t - lag, strength * fade);
            }

            double since = t - Impact;
            if (since >= 0)
            {
                // Landing: the tail squashes and springs back, the frame pulses
                double wobble = Math.Exp(-8 * since) * Math.Cos(16 * since);
                _tail.Scale.ScaleX = 1 + 0.14 * wobble;
                _tail.Scale.ScaleY = 1 - 0.2 * wobble;
                _tail.Move.X = 0;
                _tail.Move.Y = 0.6 * Math.Exp(-6 * since) * Math.Sin(12 * since);
                _tail.Turn.Angle = 0;
                double pulse = 1 + 0.1 * Math.Exp(-7 * since) * Math.Sin(13 * since);
                _pulse.ScaleX = _pulse.ScaleY = pulse;

                // Splash: flash, ripples, droplets
                double flash = Progress(since, 0, 0.4);
                _flash.Opacity = since < 0.4 ? 0.9 * (1 - flash) : 0;
                _flashScale.ScaleX = _flashScale.ScaleY = 0.3 + 1.3 * EaseOut(flash);
                for (int i = 0; i < _ripples.Length; i++)
                {
                    double p = Progress(since, i * 0.13, 0.8);
                    var (rippleRing, scale) = _ripples[i];
                    double radius = 30 + 190 * EaseOut(p);
                    double s = radius / 220;
                    scale.ScaleX = scale.ScaleY = s;
                    rippleRing.StrokeThickness = (3.2 * (1 - p) + 0.6) / Math.Max(s, 0.05);
                    rippleRing.Opacity = p > 0 && p < 1 ? 0.85 * (1 - p) : 0;
                }
                foreach (var drop in _drops) MoveDrop(drop, since - drop.Delay);
            }

            // Glow: builds with the ring, flares on landing, then breathes
            _glow.Opacity = since < 0
                ? 0.35 * ring
                : t < IntroEnd
                    ? 0.45 + 0.45 * Math.Exp(-4 * since)
                    : 0.45 + 0.08 * Math.Sin(2 * Math.PI * (t - IntroEnd) / 1.6);

            // Name
            double word = EaseOut(Progress(t, WordStart, WordTime));
            _word.Opacity = word;
            _wordMove.Y = 12 * (1 - word);

            if (t >= IntroEnd) _intro.TrySetResult();
        }

        /// <summary>The tail on its way down: a curve from the top right, turning upright and speeding up.</summary>
        private static void SetSwoop(Pose pose, double t, double opacity)
        {
            if (t < SwoopStart || opacity <= 0)
            {
                pose.Path.Opacity = 0;
                return;
            }
            double u = Progress(t, SwoopStart, Impact - SwoopStart);
            double e = Math.Pow(u, 2.1);   // accelerates into the water
            var p0 = new Vector(11, -21);
            var control = new Vector(-9, -13);
            var p = (1 - e) * (1 - e) * p0 + 2 * (1 - e) * e * control;   // end point is (0,0)
            pose.Move.X = p.X;
            pose.Move.Y = p.Y;
            pose.Turn.Angle = 30 * (1 - e);
            pose.Scale.ScaleX = pose.Scale.ScaleY = 0.82 + 0.18 * e;
            pose.Path.Opacity = opacity * Math.Clamp(u / 0.15, 0, 1);
        }

        private static void MoveDrop(Droplet drop, double age)
        {
            if (age < 0 || age > drop.Life)
            {
                drop.Shape.Opacity = 0;
                return;
            }
            const double drag = 3.0, gravity = 170, start = 16;
            double vx0 = Math.Cos(drop.Angle) * drop.Speed, vy0 = Math.Sin(drop.Angle) * drop.Speed;
            double slow = Math.Exp(-drag * age);
            double x = Center.X + Math.Cos(drop.Angle) * start + vx0 / drag * (1 - slow);
            double y = Center.Y + Math.Sin(drop.Angle) * start + vy0 / drag * (1 - slow) + gravity * age * age / 2;
            double vx = vx0 * slow, vy = vy0 * slow + gravity * age;
            double speed = Math.Sqrt(vx * vx + vy * vy);
            double life = age / drop.Life;

            drop.Move.X = x;
            drop.Move.Y = y;
            drop.Turn.Angle = Math.Atan2(vy, vx) * 180 / Math.PI;
            double size = 1 - 0.35 * life;
            drop.Stretch.ScaleX = size * (1 + Math.Min(2.2, speed / 260));   // streaks while fast, round as it slows
            drop.Stretch.ScaleY = size;
            drop.Shape.Opacity = life < 0.55 ? 1 : 1 - (life - 0.55) / 0.45;
        }

        private static double Progress(double t, double start, double duration) => Math.Clamp((t - start) / duration, 0, 1);
        private static double EaseOut(double p) => 1 - Math.Pow(1 - p, 3);
        private static double EaseOutBack(double p)
        {
            const double c1 = 1.70158, c3 = c1 + 1;
            return p <= 0 ? 0 : 1 + c3 * Math.Pow(p - 1, 3) + c1 * Math.Pow(p - 1, 2);
        }

        private static Color Blend(Color a, Color b, double amount) => Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * amount), (byte)(a.G + (b.G - a.G) * amount), (byte)(a.B + (b.B - a.B) * amount));

        #endregion
    }
}
