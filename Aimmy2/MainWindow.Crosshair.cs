using InputLogic;
using System.Windows;
using System.Windows.Controls;
using Visuality;
using Whales2.Class;

namespace Whales2
{
    /// <summary>Visuals → Crosshair: Whales' own crosshair overlay, kept out of the model's capture.</summary>
    public partial class MainWindow
    {
        private CrosshairWindow? _crosshair;

        private FrameworkElement BuildCrosshairCard()
        {
            Func<bool> on = () => IsOn("Custom Crosshair");
            Func<bool> hasGap = () => on() && CrosshairStyle() is "Cross" or "Cross and dot";

            var card = new CardBuilder(this, "Crosshair", "Your own crosshair in the middle of the screen")
                .AddToggle("Custom Crosshair", "Show crosshair",
                    "Drawn over the game in the middle of the display the model watches. The model, recordings and streams never see it")
                .AddDropdown("Crosshair Style", "Style", null, CrosshairLook.Styles, d =>
                    d.DropdownBox.SelectionChanged += (_, _) =>
                    {
                        CrosshairSettingChanged();
                        // The gap only applies to the cross styles
                        if (_pagesBuilt && !_suppressDropdownSideEffects) RefreshConditionalRows();
                    }, when: on)
                .AddColor("Crosshair Color", "Colour", null, _ => CrosshairSettingChanged(), when: on)
                .AddSlider("Crosshair Size", "Size", "px", 1, 1, 1, 40, "How long each arm is, the dot's width, or the circle's radius",
                    s => s.Slider.ValueChanged += (_, _) => CrosshairSettingChanged(), when: on)
                .AddSlider("Crosshair Thickness", "Thickness", "px", 1, 1, 1, 10, null,
                    s => s.Slider.ValueChanged += (_, _) => CrosshairSettingChanged(), when: () => on() && CrosshairStyle() != "Dot")
                .AddSlider("Crosshair Gap", "Gap", "px", 1, 1, 0, 30, "Space between the centre and each arm",
                    s => s.Slider.ValueChanged += (_, _) => CrosshairSettingChanged(), when: hasGap)
                .AddSlider("Crosshair Outline", "Outline", "px", 1, 1, 0, 3, "A dark edge that keeps it visible on bright scenes",
                    s => s.Slider.ValueChanged += (_, _) => CrosshairSettingChanged(), when: on)
                .AddSlider("Crosshair Opacity", "Opacity", "%", 1, 1, 10, 100, null,
                    s => s.Slider.ValueChanged += (_, _) => CrosshairSettingChanged(), when: on)
                .AddToggle("Crosshair Hide While Aiming", "Hide while aiming",
                    "Hidden while you hold an aim key, so it doesn't cover your sights", when: on);
            return card.Root;
        }

        private string CrosshairStyle() =>
            (_dropdowns.TryGetValue("Crosshair Style", out var dropdown) ? SelectedText(dropdown) : null)
            ?? Dictionary.dropdownState["Crosshair Style"]?.ToString() ?? "Cross";

        /// <summary>The crosshair switch or "Hide while aiming" changed (also replayed at start).</summary>
        private void ApplyCrosshairToggle() => UpdateCrosshair(create: true);

        /// <summary>After a config load: redraw the crosshair if it's up. Runs before the pages and the display exist at start.</summary>
        private void RefreshCrosshairFromSettings()
        {
            if (_crosshair != null) UpdateCrosshair(create: false);
        }

        private void CrosshairSettingChanged()
        {
            if (_crosshair != null) UpdateCrosshair(create: false);
            UpdateVisualPreview();
        }

        /// <summary>An aim key went down or up: hide or show the crosshair if "Hide while aiming" is on.</summary>
        private void UpdateCrosshairForAimKey()
        {
            if (_crosshair == null) return;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(UpdateCrosshairForAimKey);
                return;
            }
            _crosshair.SetDrawingHidden(CrosshairHiddenForAim());
        }

        private static bool CrosshairHiddenForAim() =>
            IsOn("Crosshair Hide While Aiming") &&
            (InputBindingManager.IsHoldingBinding("Aim Keybind") || InputBindingManager.IsHoldingBinding("Second Aim Keybind"));

        private void UpdateCrosshair(bool create)
        {
            if (!IsOn("Custom Crosshair"))
            {
                _crosshair?.Hide();
                return;
            }
            try
            {
                if (_crosshair == null)
                {
                    if (!create) return;
                    _crosshair = new CrosshairWindow();
                }
                _crosshair.Apply(CrosshairLook.FromSettings());
                _crosshair.SetDrawingHidden(CrosshairHiddenForAim());
                if (!_crosshair.IsVisible) _crosshair.Show();
            }
            catch (Exception ex)
            {
                global::Other.LogManager.Log(global::Other.LogManager.LogLevel.Error, $"The crosshair couldn't be shown: {ex.Message}", true);
            }
        }

        private void CloseCrosshair()
        {
            try { _crosshair?.Close(); } catch { }
            _crosshair = null;
        }

        /// <summary>The Visuals preview draws the custom crosshair in place of the plain one while it's on.</summary>
        private static bool DrawCustomCrosshairInPreview(Canvas canvas, double cx, double cy, double onePixel)
        {
            if (!IsOn("Custom Crosshair")) return false;
            // The preview's units are overlay DIPs (like the FOV ring next to it): one screen pixel is 1 / the DPI scale.
            // Lines stay at least one preview pixel wide so a thin crosshair doesn't vanish in the scaled-down picture.
            double unit = 1 / Math.Max(global::Class.WinAPICaller.scalingFactorX, 0.1f);
            var group = CrosshairLook.FromSettings().Draw(cx, cy, unit, minLine: onePixel);
            Canvas.SetLeft(group, 0);
            Canvas.SetTop(group, 0);
            canvas.Children.Add(group);
            return true;
        }
    }
}
