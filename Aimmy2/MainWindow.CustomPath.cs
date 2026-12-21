using Whales2.Class;
using Whales2.UILibrary;
using InputLogic;
using System.Windows;
using System.Windows.Controls;

namespace Whales2
{
    /// <summary>
    /// Aim page: the editor for the "Custom" movement path (shown when Custom is picked). The curve is stored as
    /// one string in sliderSettings so it travels with configs, and parsed here on the UI thread into the
    /// immutable <see cref="CustomPath.Current"/> that the aim thread reads.
    /// </summary>
    public partial class MainWindow
    {
        private const string CustomPathKey = "Custom Path";

        private PathCurveEditor? _curveEditor;
        private ASlider? _customBowSlider;
        private AToggle? _customMirrorToggle;
        private bool _syncingCustomPath;

        private FrameworkElement BuildCustomPathEditor()
        {
            var root = new StackPanel();

            _curveEditor = new PathCurveEditor { Margin = new Thickness(14, 4, 14, 0) };
            _curveEditor.Changed += shape => ApplyCustomPath(shape);
            root.Children.Add(_curveEditor);

            var hint = MakeSmall("Drag the two handles. Steeper is faster; above the target line it overshoots, below the start line it pulls back first.", 11.5);
            hint.Margin = new Thickness(16, 6, 16, 4);
            root.Children.Add(hint);

            _customBowSlider = new ASlider("Bow", "%", 1, "How far the route curves to the side, as a share of the distance. Below 0 bows the other way")
            {
                Slider = { Minimum = -CustomPath.MaxBow * 100, Maximum = CustomPath.MaxBow * 100, TickFrequency = 1 }
            };
            _customBowSlider.Slider.ValueChanged += (_, _) =>
            {
                if (!_syncingCustomPath) ApplyCustomPath(CustomPath.Current.WithBow(_customBowSlider.Slider.Value / 100));
            };
            root.Children.Add(_customBowSlider);

            _customMirrorToggle = new AToggle("Random side", "Bow left or right at random on each new target, so the route doesn't repeat");
            _customMirrorToggle.Reader.Click += (_, _) => ApplyCustomPath(CustomPath.Current.WithMirror(!CustomPath.Current.Mirror));
            root.Children.Add(_customMirrorToggle);

            var reset = MakeButton("Reset curve", () => ApplyCustomPath(CustomPath.Default));
            reset.Height = 28;
            reset.HorizontalAlignment = HorizontalAlignment.Left;
            reset.Margin = new Thickness(14, 4, 14, 8);
            root.Children.Add(reset);

            SyncCustomPathControls();
            return root;
        }

        /// <summary>Reads the Custom curve from the loaded settings (start-up and every config load).</summary>
        private void LoadCustomPathFromSettings()
        {
            string? text = Dictionary.sliderSettings.TryGetValue(CustomPathKey, out var value) ? value?.ToString() : null;
            CustomPath.Current = CustomPath.Parse(text);
            SyncCustomPathControls();
        }

        private void ApplyCustomPath(CustomPath shape)
        {
            CustomPath.Current = shape;
            Dictionary.sliderSettings[CustomPathKey] = shape.Format();
            SyncCustomPathControls();
            SimulateMovementPath();
        }

        /// <summary>Shows the current curve in the editor's controls without feeding the change back.</summary>
        private void SyncCustomPathControls()
        {
            var shape = CustomPath.Current;
            _syncingCustomPath = true;
            try
            {
                if (_curveEditor != null && !_curveEditor.Value.SameAs(shape)) _curveEditor.Value = shape;
                if (_customBowSlider != null)
                {
                    _customBowSlider.Slider.Value = Math.Round(shape.Bow * 100);
                    _customBowSlider.RefreshValueText();
                }
                if (_customMirrorToggle != null && _customMirrorToggle.IsOn != shape.Mirror)
                    UpdateToggleUI(_customMirrorToggle, shape.Mirror);
            }
            finally
            {
                _syncingCustomPath = false;
            }
        }

        /// <summary>Called after settings are (re)loaded: the zones and the Custom curve aren't bound to normal controls.</summary>
        private void LoadAimShapesFromSettings()
        {
            LoadExclusionZonesFromSettings();
            LoadCustomPathFromSettings();
            // Also called before the pages are built: these must cope with no controls yet
            RefreshCrosshairFromSettings();
            RefreshRadarFromSettings();
        }
    }
}
