using InputLogic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Whales2.UILibrary
{
    /// <summary>
    /// Graph of the Custom path's easing: time from left to right, progress towards the target from bottom to top.
    /// The two round handles are the bezier's control points; drag them to reshape the curve. Time stays 0..1;
    /// progress may dip below the start or overshoot the target line.
    /// </summary>
    internal sealed class PathCurveEditor : Border
    {
        private const double W = 420, H = 190;
        private const double PlotLeft = 54, PlotRight = W - 16, PlotTop = 12, PlotBottom = H - 24;
        private const double HandleRadius = 6.5, GrabRadius = 14;

        private static readonly Brush GridBrush = Frozen(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF));
        private static readonly Brush GuideBrush = Frozen(Color.FromArgb(0x40, 0xC3, 0xCD, 0xD3));
        private static readonly Brush ArmBrush = Frozen(Color.FromArgb(0x90, 0xC3, 0xCD, 0xD3));
        private static readonly Brush LabelBrush = Frozen(Color.FromRgb(0x8D, 0x99, 0xA3));

        private readonly Canvas _canvas = new() { Width = W, Height = H, ClipToBounds = true, Background = Brushes.Transparent };
        private CustomPath _value = CustomPath.Default;
        private int _dragging;   // 0 none, 1 first handle, 2 second handle
        private int _hover;

        /// <summary>Raised while a handle is dragged, with the new curve (bow and random side are kept).</summary>
        public event Action<CustomPath>? Changed;

        public CustomPath Value
        {
            get => _value;
            set
            {
                _value = value ?? CustomPath.Default;
                Redraw();
            }
        }

        public PathCurveEditor()
        {
            Background = Frozen(Color.FromRgb(0x0E, 0x13, 0x17));
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(10);
            Padding = new Thickness(10);
            SetResourceReference(BorderBrushProperty, "UI.Box");
            Child = new Viewbox { Stretch = Stretch.Uniform, Child = _canvas };

            _canvas.MouseLeftButtonDown += (_, e) =>
            {
                _dragging = HandleAt(e.GetPosition(_canvas));
                if (_dragging == 0) return;
                _canvas.CaptureMouse();
                e.Handled = true;
            };
            _canvas.MouseMove += (_, e) =>
            {
                var p = e.GetPosition(_canvas);
                if (_dragging == 0)
                {
                    int hover = HandleAt(p);
                    _canvas.Cursor = hover != 0 ? Cursors.Hand : null;
                    if (hover != _hover) { _hover = hover; Redraw(); }
                    return;
                }
                DragTo(p);
            };
            _canvas.MouseLeftButtonUp += (_, _) =>
            {
                if (_canvas.IsMouseCaptured) _canvas.ReleaseMouseCapture();
            };
            _canvas.LostMouseCapture += (_, _) => _dragging = 0;
            _canvas.MouseLeave += (_, _) =>
            {
                if (_dragging != 0 || _hover == 0) return;
                _hover = 0;
                Redraw();
            };

            Redraw();
        }

        private void DragTo(Point p)
        {
            double x = Math.Clamp(FromX(p.X), 0, 1);
            double y = Math.Clamp(FromY(p.Y), CustomPath.MinY, CustomPath.MaxY);
            var next = _dragging == 1
                ? _value.WithHandles(x, y, _value.X2, _value.Y2)
                : _value.WithHandles(_value.X1, _value.Y1, x, y);
            if (next.SameAs(_value)) return;

            _value = next;
            Redraw();
            Changed?.Invoke(next);
        }

        private int HandleAt(Point p)
        {
            double d1 = Distance(p, ToPoint(_value.X1, _value.Y1));
            double d2 = Distance(p, ToPoint(_value.X2, _value.Y2));
            if (Math.Min(d1, d2) > GrabRadius) return 0;
            return d1 <= d2 ? 1 : 2;
        }

        private void Redraw()
        {
            _canvas.Children.Clear();

            for (double gx = 0; gx <= 1.0001; gx += 0.25)
                AddLine(ToX(gx), PlotTop, ToX(gx), PlotBottom, GridBrush, 1);
            for (double gy = CustomPath.MinY; gy <= CustomPath.MaxY + 0.0001; gy += 0.25)
                AddLine(PlotLeft, ToY(gy), PlotRight, ToY(gy), GridBrush, 1);

            // Start and target lines
            AddLine(PlotLeft, ToY(0), PlotRight, ToY(0), GuideBrush, 1, dashed: true);
            AddLine(PlotLeft, ToY(1), PlotRight, ToY(1), GuideBrush, 1, dashed: true);
            AddLabel("target", 4, ToY(1) - 8);
            AddLabel("start", 4, ToY(0) - 8);
            AddLabel("time →", PlotRight - 38, PlotBottom + 5);

            // Handle arms, then the curve on top
            var start = ToPoint(0, 0);
            var end = ToPoint(1, 1);
            var h1 = ToPoint(_value.X1, _value.Y1);
            var h2 = ToPoint(_value.X2, _value.Y2);
            AddLine(start.X, start.Y, h1.X, h1.Y, ArmBrush, 1);
            AddLine(end.X, end.Y, h2.X, h2.Y, ArmBrush, 1);

            var curve = new PointCollection();
            for (int i = 0; i <= 64; i++)
            {
                var (x, y) = _value.CurvePoint(i / 64.0);
                curve.Add(ToPoint(x, y));
            }
            var line = new Polyline { Points = curve, StrokeThickness = 2.5, StrokeLineJoin = PenLineJoin.Round };
            line.SetResourceReference(Shape.StrokeProperty, "ThemeColor");
            _canvas.Children.Add(line);

            AddDot(start, 3.5, ArmBrush, null);
            AddDot(end, 3.5, ArmBrush, null);
            AddDot(h1, _hover == 1 || _dragging == 1 ? HandleRadius + 1.5 : HandleRadius, null, Brushes.White);
            AddDot(h2, _hover == 2 || _dragging == 2 ? HandleRadius + 1.5 : HandleRadius, null, Brushes.White);
        }

        private static double ToX(double x) => PlotLeft + (PlotRight - PlotLeft) * x;
        private static double ToY(double y) => PlotBottom - (PlotBottom - PlotTop) * (y - CustomPath.MinY) / (CustomPath.MaxY - CustomPath.MinY);
        private static double FromX(double x) => (x - PlotLeft) / (PlotRight - PlotLeft);
        private static double FromY(double y) => CustomPath.MinY + (PlotBottom - y) / (PlotBottom - PlotTop) * (CustomPath.MaxY - CustomPath.MinY);
        private static Point ToPoint(double x, double y) => new(ToX(x), ToY(y));

        private void AddLine(double x1, double y1, double x2, double y2, Brush brush, double thickness, bool dashed = false)
        {
            _canvas.Children.Add(new Line
            {
                X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = brush, StrokeThickness = thickness,
                StrokeDashArray = dashed ? new DoubleCollection { 4, 4 } : null
            });
        }

        private void AddLabel(string text, double left, double top)
        {
            var label = new TextBlock { Text = text, FontSize = 11, Foreground = LabelBrush };
            label.SetResourceReference(TextBlock.FontFamilyProperty, "UIFont");
            Canvas.SetLeft(label, left);
            Canvas.SetTop(label, top);
            _canvas.Children.Add(label);
        }

        /// <param name="fill">Null fills in the theme colour.</param>
        private void AddDot(Point centre, double radius, Brush? fill, Brush? stroke)
        {
            var dot = new Ellipse { Width = radius * 2, Height = radius * 2, Stroke = stroke, StrokeThickness = 1.5 };
            if (fill != null) dot.Fill = fill;
            else dot.SetResourceReference(Shape.FillProperty, "ThemeColor");
            Canvas.SetLeft(dot, centre.X - radius);
            Canvas.SetTop(dot, centre.Y - radius);
            _canvas.Children.Add(dot);
        }

        private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
    }
}
