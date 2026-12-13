using Class;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Whales2.AILogic;
using Whales2.Class;
using Whales2.Theme;

namespace Visuality
{
    /// <summary>
    /// Full-screen editor for exclusion zones, laid over the selected display: drag on empty space to draw a zone,
    /// drag a zone to move it, drag its edges or corners to resize, right-click or Delete removes one, Enter or Esc
    /// finishes. Zones are kept normalised to the display (0..1), the same as they are stored.
    /// </summary>
    internal sealed class ExclusionZoneEditor : Window
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        private const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
        private const double Grip = 7, HandleSize = 9, MinSide = 12, MinDraw = 8;

        private enum DragMode { None, Draw, Move, Resize }

        private readonly List<ZoneRect> _zones;   // normalised
        private readonly ZoneRect _searchArea;    // normalised
        private readonly Canvas _surface;
        private readonly Border _banner;
        private readonly TextBlock _note;
        private readonly Color _accent;
        private readonly Brush _zoneFill, _zoneStroke, _selectedStroke, _handleFill, _guideStroke;

        private DragMode _drag;
        private ZoneHandle _handle;
        private int _selected = -1;
        private Point _dragStart;
        private ZoneRect _dragZone;               // DIPs, at the start of the drag
        private ZoneRect? _draft;                 // DIPs, while drawing

        /// <summary>The zones when the editor closed (normalised to the display).</summary>
        public IReadOnlyList<ZoneRect> Zones => _zones;

        /// <param name="zones">Zones to start from (normalised).</param>
        /// <param name="searchArea">Where the model looks with the crosshair in the middle of the screen (normalised), drawn as a guide.</param>
        public ExclusionZoneEditor(IEnumerable<ZoneRect> zones, ZoneRect searchArea)
        {
            _zones = ExclusionZones.Sanitize(zones).ToList();
            _searchArea = searchArea;
            _accent = ThemeManager.ThemeColor;
            _zoneFill = Frozen(Color.FromArgb(0x40, _accent.R, _accent.G, _accent.B));
            _zoneStroke = Frozen(_accent);
            _selectedStroke = Frozen(Colors.White);
            _handleFill = Frozen(Colors.White);
            _guideStroke = Frozen(Color.FromArgb(0xB0, 0xC3, 0xCD, 0xD3));

            Title = "Exclusion zones";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = DisplayManager.ScreenLeft / WinAPICaller.scalingFactorX;
            Top = DisplayManager.ScreenTop / WinAPICaller.scalingFactorY;
            Width = DisplayManager.ScreenWidth / WinAPICaller.scalingFactorX;
            Height = DisplayManager.ScreenHeight / WinAPICaller.scalingFactorY;
            // Buttons on this window use the theme colour like the main window does
            Resources["ThemeColor"] = Frozen(_accent);
            ThemeManager.ExcludeWindowFromBackground(this);

            // A faint tint: the game stays visible, and fully transparent pixels would not receive the mouse
            _surface = new Canvas { Background = Frozen(Color.FromArgb(0x30, 0, 0, 0)), Cursor = Cursors.Cross, ClipToBounds = true };
            _surface.MouseLeftButtonDown += Surface_MouseLeftButtonDown;
            _surface.MouseMove += Surface_MouseMove;
            _surface.MouseLeftButtonUp += Surface_MouseLeftButtonUp;
            _surface.MouseRightButtonUp += Surface_MouseRightButtonUp;
            _surface.LostMouseCapture += (_, _) => EndDrag();
            _surface.SizeChanged += (_, _) => Redraw();

            _note = new TextBlock { Style = (Style)FindResource("UI.Small"), Margin = new Thickness(0, 6, 0, 0) };
            _banner = BuildBanner();

            var root = new Grid();
            root.Children.Add(_surface);
            root.Children.Add(_banner);
            Content = root;

            PreviewKeyDown += OnKeyDown;
            UpdateNote();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            // Cover exactly the selected display, in physical pixels, like the FOV overlay
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                SetWindowPos(hwnd, IntPtr.Zero, DisplayManager.ScreenLeft, DisplayManager.ScreenTop,
                    DisplayManager.ScreenWidth, DisplayManager.ScreenHeight, SWP_NOZORDER | SWP_NOACTIVATE);
            }
        }

        private Border BuildBanner()
        {
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = "Exclusion zones", Style = (Style)FindResource("UI.CardTitle") });
            text.Children.Add(new TextBlock
            {
                Text = "Targets whose middle is inside a zone are ignored. Drag to draw a zone, drag a zone to move it, " +
                       "drag its edges or corners to resize it. Right-click or Delete removes one. Enter or Esc when you're done.",
                Style = (Style)FindResource("UI.CardSubtitle"),
                MaxWidth = 520
            });
            text.Children.Add(_note);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            var done = new Button { Content = "Done", Style = (Style)FindResource("UI.PrimaryButton") };
            done.Click += (_, _) => Close();
            var move = new Button { Content = "Move this box", Style = (Style)FindResource("UI.GhostButton"), Margin = new Thickness(8, 0, 0, 0) };
            move.Click += (_, _) =>
            {
                bool top = _banner!.VerticalAlignment == VerticalAlignment.Top;
                _banner.VerticalAlignment = top ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            };
            buttons.Children.Add(done);
            buttons.Children.Add(move);
            text.Children.Add(buttons);

            return new Border
            {
                Background = (Brush)FindResource("UI.CardBg"),
                BorderBrush = (Brush)FindResource("UI.Box"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(18, 14, 18, 14),
                Margin = new Thickness(24),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Child = text
            };
        }

        #region Mouse and keys

        private double SurfaceWidth => Math.Max(1, _surface.ActualWidth);
        private double SurfaceHeight => Math.Max(1, _surface.ActualHeight);

        private ZoneRect ToDips(ZoneRect zone) => ZoneEditing.Denormalize(zone, SurfaceWidth, SurfaceHeight);
        private ZoneRect ToNormal(ZoneRect zone) => ZoneEditing.Normalize(zone, SurfaceWidth, SurfaceHeight);

        /// <summary>The topmost zone under the point (the last drawn is on top), and which part of it.</summary>
        private (int Index, ZoneHandle Handle) ZoneAt(Point p)
        {
            if (_selected >= 0 && _selected < _zones.Count)
            {
                var handle = ZoneEditing.HitTest(ToDips(_zones[_selected]), p.X, p.Y, Grip);
                if (handle != ZoneHandle.None) return (_selected, handle);
            }
            for (int i = _zones.Count - 1; i >= 0; i--)
            {
                var handle = ZoneEditing.HitTest(ToDips(_zones[i]), p.X, p.Y, Grip);
                if (handle != ZoneHandle.None) return (i, handle);
            }
            return (-1, ZoneHandle.None);
        }

        private void Surface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var p = e.GetPosition(_surface);
            var (index, handle) = ZoneAt(p);
            _dragStart = p;

            if (index >= 0)
            {
                _selected = index;
                _handle = handle;
                _drag = handle == ZoneHandle.Move ? DragMode.Move : DragMode.Resize;
                _dragZone = ToDips(_zones[index]);
            }
            else if (_zones.Count >= ExclusionZones.MaxZones)
            {
                _selected = -1;
                UpdateNote($"That's the most zones there can be ({ExclusionZones.MaxZones}). Remove one to draw another.");
                Redraw();
                return;
            }
            else
            {
                _selected = -1;
                _drag = DragMode.Draw;
                _draft = ZoneEditing.FromCorners(p.X, p.Y, p.X, p.Y, SurfaceWidth, SurfaceHeight);
            }

            _banner.IsHitTestVisible = false;
            _banner.Opacity = 0.25;   // so zones can be drawn under it
            _surface.CaptureMouse();
            e.Handled = true;
            Redraw();
        }

        private void Surface_MouseMove(object sender, MouseEventArgs e)
        {
            var p = e.GetPosition(_surface);
            if (_drag == DragMode.None)
            {
                _surface.Cursor = CursorFor(ZoneAt(p).Handle);
                return;
            }

            double dx = p.X - _dragStart.X, dy = p.Y - _dragStart.Y;
            switch (_drag)
            {
                case DragMode.Draw:
                    _draft = ZoneEditing.FromCorners(_dragStart.X, _dragStart.Y, p.X, p.Y, SurfaceWidth, SurfaceHeight);
                    break;
                case DragMode.Move:
                    _zones[_selected] = ToNormal(ZoneEditing.Move(_dragZone, dx, dy, SurfaceWidth, SurfaceHeight));
                    break;
                case DragMode.Resize:
                    _zones[_selected] = ToNormal(ZoneEditing.Resize(_dragZone, _handle, dx, dy, MinSide, SurfaceWidth, SurfaceHeight));
                    break;
            }
            Redraw();
        }

        private void Surface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_drag == DragMode.Draw && _draft is ZoneRect draft)
            {
                if (draft.W >= MinDraw && draft.H >= MinDraw)
                {
                    _zones.Add(ToNormal(draft));
                    _selected = _zones.Count - 1;
                }
            }
            if (_surface.IsMouseCaptured) _surface.ReleaseMouseCapture();
            EndDrag();
            UpdateNote();
        }

        private void EndDrag()
        {
            _drag = DragMode.None;
            _draft = null;
            _banner.IsHitTestVisible = true;
            _banner.Opacity = 1;
            Redraw();
        }

        private void Surface_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_drag != DragMode.None) return;
            var (index, _) = ZoneAt(e.GetPosition(_surface));
            if (index < 0) return;
            RemoveZone(index);
            e.Handled = true;
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Delete:
                case Key.Back:
                    if (_drag == DragMode.None && _selected >= 0) RemoveZone(_selected);
                    e.Handled = true;
                    break;
                case Key.Enter:
                case Key.Escape:
                    e.Handled = true;
                    Close();
                    break;
            }
        }

        private void RemoveZone(int index)
        {
            _zones.RemoveAt(index);
            _selected = -1;
            UpdateNote();
            Redraw();
        }

        private static Cursor CursorFor(ZoneHandle handle) => handle switch
        {
            ZoneHandle.Move => Cursors.SizeAll,
            ZoneHandle.Left or ZoneHandle.Right => Cursors.SizeWE,
            ZoneHandle.Top or ZoneHandle.Bottom => Cursors.SizeNS,
            ZoneHandle.TopLeft or ZoneHandle.BottomRight => Cursors.SizeNWSE,
            ZoneHandle.TopRight or ZoneHandle.BottomLeft => Cursors.SizeNESW,
            _ => Cursors.Cross
        };

        #endregion

        #region Drawing

        private void UpdateNote(string? message = null)
        {
            int count = _zones.Count;
            _note.Text = message ?? $"{(count == 0 ? "No zones yet" : count == 1 ? "1 zone" : $"{count} zones")}  ·  aiming and hotkeys are paused while this is open";
        }

        private void Redraw()
        {
            _surface.Children.Clear();
            if (_surface.ActualWidth <= 0) return;

            // Where the model looks when your crosshair is in the middle; zones outside it change nothing
            var area = ToDips(_searchArea);
            if (area.W > 0 && area.H > 0)
            {
                Add(new Rectangle
                {
                    Width = area.W, Height = area.H, Stroke = _guideStroke, StrokeThickness = 1.5,
                    StrokeDashArray = new DoubleCollection { 6, 5 }
                }, area.X, area.Y);
                Add(new TextBlock { Text = "Search area (FOV)", Style = (Style)FindResource("UI.Small"), Foreground = _guideStroke }, area.X + 6, area.Bottom - 22);
            }

            for (int i = 0; i < _zones.Count; i++)
            {
                var zone = ToDips(_zones[i]);
                bool selected = i == _selected;
                Add(new Rectangle
                {
                    Width = zone.W, Height = zone.H, Fill = _zoneFill,
                    Stroke = selected ? _selectedStroke : _zoneStroke, StrokeThickness = 2
                }, zone.X, zone.Y);
                if (selected) AddHandles(zone);
            }

            if (_draft is ZoneRect draft)
            {
                Add(new Rectangle
                {
                    Width = draft.W, Height = draft.H, Fill = _zoneFill, Stroke = _selectedStroke, StrokeThickness = 2,
                    StrokeDashArray = new DoubleCollection { 4, 3 }
                }, draft.X, draft.Y);
            }
        }

        private void AddHandles(ZoneRect zone)
        {
            double[] xs = { zone.X, zone.X + zone.W / 2, zone.Right };
            double[] ys = { zone.Y, zone.Y + zone.H / 2, zone.Bottom };
            foreach (double x in xs)
            {
                foreach (double y in ys)
                {
                    if (x == xs[1] && y == ys[1]) continue;
                    Add(new Rectangle { Width = HandleSize, Height = HandleSize, Fill = _handleFill, Stroke = _zoneStroke, StrokeThickness = 1.5 },
                        x - HandleSize / 2, y - HandleSize / 2);
                }
            }
        }

        private void Add(UIElement element, double left, double top)
        {
            element.IsHitTestVisible = false;
            Canvas.SetLeft(element, left);
            Canvas.SetTop(element, top);
            _surface.Children.Add(element);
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
