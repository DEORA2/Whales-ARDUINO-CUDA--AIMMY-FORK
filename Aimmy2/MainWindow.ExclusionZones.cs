using Whales2.AILogic;
using Whales2.Class;
using Whales2.Other;
using Whales2.UILibrary;
using Other;
using System.Windows;
using Visuality;

namespace Whales2
{
    /// <summary>
    /// Aim page: exclusion zones (parts of the screen where detections are ignored). The zones are stored as one
    /// string in sliderSettings, so they travel with configs (they belong to a game, not to a PC); the on/off
    /// switch is a normal toggle.
    /// </summary>
    public partial class MainWindow
    {
        private const string ExclusionZonesKey = "Exclusion Zones";

        private APButton? _zoneEditButton;
        private ExclusionZoneEditor? _zoneEditor;
        private bool _minimizedForZones;

        private APButton BuildZoneEditButton()
        {
            _zoneEditButton = new APButton("Edit exclusion zones", "");
            _zoneEditButton.Reader.Click += (_, _) => OpenExclusionZoneEditor();
            UpdateZoneSummary();
            return _zoneEditButton;
        }

        private void UpdateZoneSummary()
        {
            if (_zoneEditButton == null) return;
            int count = ExclusionZones.Current.Length;
            RowText.SetDescription(_zoneEditButton.RowDescription, count == 0
                ? "No zones yet. Draw them right on your screen; Whales hides while you do."
                : $"{count} zone{(count == 1 ? "" : "s")} in this config. Click to change them on your screen.");
        }

        /// <summary>Reads the zones from the loaded settings (start-up and every config load).</summary>
        private void LoadExclusionZonesFromSettings()
        {
            string? text = Dictionary.sliderSettings.TryGetValue(ExclusionZonesKey, out var value) ? value?.ToString() : null;
            ExclusionZones.Set(ExclusionZones.Parse(text));
            UpdateZoneSummary();
        }

        private void OpenExclusionZoneEditor()
        {
            if (_zoneEditor != null)
            {
                _zoneEditor.Activate();
                return;
            }

            try
            {
                _zoneEditor = new ExclusionZoneEditor(ExclusionZones.Current, SearchAreaOnDisplay());
                _zoneEditor.Closed += (_, _) => OnZoneEditorClosed();
                ExclusionZones.EditorOpen = true;

                // Whales would cover the game's HUD you want to draw over
                _minimizedForZones = WindowState != WindowState.Minimized;
                if (_minimizedForZones) WindowState = WindowState.Minimized;

                StreamGuardManager.ProtectWindow(_zoneEditor);
                _zoneEditor.Show();
                _zoneEditor.Activate();
            }
            catch (Exception ex)
            {
                _zoneEditor = null;
                ExclusionZones.EditorOpen = false;
                if (_minimizedForZones) WindowState = WindowState.Normal;
                LogManager.Log(LogManager.LogLevel.Error, $"Couldn't open the zone editor: {ex.Message}", true);
            }
        }

        private void OnZoneEditorClosed()
        {
            var editor = _zoneEditor;
            _zoneEditor = null;
            ExclusionZones.EditorOpen = false;
            if (editor == null) return;

            var zones = ExclusionZones.Sanitize(editor.Zones);
            Dictionary.sliderSettings[ExclusionZonesKey] = ExclusionZones.Format(zones);
            ExclusionZones.Set(zones);
            UpdateZoneSummary();

            if (_minimizedForZones)
            {
                _minimizedForZones = false;
                try
                {
                    WindowState = WindowState.Normal;
                    Activate();
                }
                catch (InvalidOperationException)
                {
                    // Whales is closing (the editor closes with it)
                }
            }

            LogManager.Log(LogManager.LogLevel.Info, zones.Length == 0
                ? "No exclusion zones set."
                : $"{zones.Length} exclusion zone{(zones.Length == 1 ? "" : "s")} set.", true, 3000);
        }

        /// <summary>The FOV square around the middle of the selected display, normalised to the display (a guide in the editor).</summary>
        private static ZoneRect SearchAreaOnDisplay()
        {
            double width = DisplayManager.ScreenWidth, height = DisplayManager.ScreenHeight;
            if (width <= 0 || height <= 0) return default;

            int imageSize = FileManager.AIManager?.IMAGE_SIZE ?? 0;
            if (imageSize <= 0 && !int.TryParse(Dictionary.dropdownState["Image Size"]?.ToString(), out imageSize))
                imageSize = 640;
            double fov = Math.Min(Convert.ToDouble(Dictionary.sliderSettings["FOV Size"]), imageSize);

            return new ZoneRect(0.5 - fov / width / 2, 0.5 - fov / height / 2, fov / width, fov / height);
        }
    }
}
