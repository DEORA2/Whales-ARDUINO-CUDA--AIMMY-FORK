using Visuality;

namespace Whales2.Class
{
    public static class Dictionary
    {
        public static string lastLoadedModel = "N/A";
        public static string lastLoadedConfig = "N/A";
        public static DetectedPlayerWindow? DetectedPlayerOverlay;
        public static FOV? FOVWindow;

        public static Dictionary<string, dynamic> bindingSettings = new()
        {
            { "Aim Keybind", "Right"},
            { "Second Aim Keybind", "LMenu"},
            { "Dynamic FOV Keybind", "Left"},
            { "Emergency Stop Keybind", "Delete"},
            { "Model Switch Keybind", "OemPipe"}
        };

        public static Dictionary<string, dynamic> sliderSettings = new()
        {
            { "Suggested Model", ""},
            { "FOV Size", 640 },
            { "Dynamic FOV Size", 200 },
            { "Mouse Sensitivity (+/-)", 0.80 },
            { "Mouse Jitter", 4 },
            { "Sticky Aim Threshold", 50 },
            { "Y Offset (Up/Down)", 0 },
            { "Y Offset (%)", 50 },
            { "X Offset (Left/Right)", 0 },
            { "X Offset (%)", 50 },
            { "EMA Smoothening", 0.5},
            { "Kalman Lead Time", 0.10 },
            { "WiseTheFox Lead Time", 0.15 },
            { "Shalloe Lead Multiplier", 3.0 },
            { "Auto Trigger Delay", 0.1 },
            { "AI Minimum Confidence", 45 },
            { "AI Confidence Font Size", 20 },
            { "Corner Radius", 0 },
            { "Border Thickness", 1 },
            { "Opacity", 1 },
            // Strings, so they travel with configs: zones as "x,y,w,h;..." (0..1 of the display),
            // the Custom movement path as "x1,y1,x2,y2,bow,random side"
            { "Exclusion Zones", "" },
            { "Custom Path", "0.25,0.1,0.25,1,0.12,0" },
            // Custom crosshair (Visuals): sizes in screen pixels, opacity in %
            { "Crosshair Size", 10 },
            { "Crosshair Thickness", 2 },
            { "Crosshair Gap", 4 },
            { "Crosshair Outline", 1 },
            { "Crosshair Opacity", 100 },
            // Radar: what counts as a sound (dBFS, ms, Hz), its look, and the in-game radar (screen pixels, %)
            { "Radar Noise Floor", -75 },
            { "Radar Onset", 6 },
            { "Radar Shot Threshold", 0.5 },
            { "Radar Distance Range", 28 },
            { "Radar Suppression", 300 },
            { "Radar Low Cut", 150 },
            { "Radar High Cut", 6000 },
            { "Radar Rings", 4 },
            { "Radar Blip Size", 100 },
            { "Radar Fade", 2.5 },
            { "Radar Background", 85 },
            { "Radar Overlay Size", 260 },
            { "Radar Overlay X", 24 },
            { "Radar Overlay Y", 24 },
            { "Radar Overlay Opacity", 90 }
        };

        // Make sure the Settings Name is the EXACT Same as the Toggle Name or I will smack you :joeangy:
        // nori
        public static Dictionary<string, dynamic> toggleState = new()
        {
            { "Aim Assist", false },
            { "Sticky Aim", false },
            { "Constant AI Tracking", false },
            { "Predictions", false },
            { "EMA Smoothening", false },
            { "Enable Model Switch Keybind", true },
            { "Auto Trigger", false },
            { "FOV", false },
            { "Dynamic FOV", false },
            { "Third Person Support", false },
            { "Masking", false },
            { "Show Detected Player", false },
            { "Cursor Check", false },
            { "Spray Mode", false },
            //{ "Only When Held", false },
            { "Show FOV", true },
            { "Show AI Confidence", false },
            { "Show Tracers", false },
            { "Collect Data While Playing", false },
            { "Auto Label Data", false },
            { "LG HUB Mouse Movement", false },
            { "Mouse Background Effect", true },
            { "Debug Mode", false },
            { "UI TopMost", false },
            { "Check For Updates On Start", true },
            // Find CUDA 13 / cuDNN 9 on start: put them on PATH, or offer to download them
            { "Set Up CUDA On Start", true },
            // CUDA build: DirectX capture resized and converted on the graphics card and handed to CUDA / TensorRT in VRAM
            { "GPU Capture", true },
            //--
            { "StreamGuard", false },
            //--
            { "X Axis Percentage Adjustment", false },
            { "Y Axis Percentage Adjustment", false },
            // New UI: shows the rarely-needed rows marked as advanced
            { "Show Advanced Settings", false },
            // Simple layout: one column, only the main options, quieter header
            { "Simple Layout", false },
            // RP2350 setup: save the board's firmware before flashing
            { "RP2350 Backup Firmware", true },
            { "Exclusion Zones", false },
            { "Reactive FOV Ring", true },
            // Aim assist toggle / next model keys: a label at the top of the screen, and a tone (off unless chosen)
            { "Show Hotkey Notice", true },
            { "Hotkey Sound", false },
            // Settings → Phone remote: a page on the home network (off: nothing listens)
            { "Phone Remote", false },
            // Visuals → Crosshair: Whales' own crosshair, kept out of the model's capture
            { "Custom Crosshair", false },
            { "Crosshair Hide While Aiming", true },
            // Models → Game profiles: load a config and model when a listed game comes to the front
            { "Game Profiles", false },
            // Radar: listening, the in-game radar and pop-out, the look, and which sounds show
            { "Audio Radar", false },
            { "Radar Overlay", false },
            { "Radar Popout On Top", true },
            { "Radar Sweep", true },
            { "Radar Labels", true },
            { "Radar Trails", true },
            { "Radar Ignore Centered", true },
            { "Radar Show Shots", true },
            { "Radar Show Steps", true },
            { "Radar Show Sounds", true }
        };

        public static Dictionary<string, dynamic> minimizeState = new()
        {
            { "Aim Assist", false },
            { "Aim Config", false },
            { "Predictions", false },
            { "Auto Trigger", false },
            { "FOV Config", false },
            { "ESP Config", false },
            { "Model Settings", false },
            { "Settings Menu", false },
            { "X/Y Percentage Adjustment", false },
            { "Theme Settings", false },
            { "Screen Settings", false}
        };

        public static Dictionary<string, dynamic> dropdownState = new()
        {
            { "Prediction Method", "Kalman Filter" },
            { "Detection Area Type", "Closest to Center Screen" },
            { "Aiming Boundaries Alignment", "Center" },
            { "Mouse Movement Method", "Mouse Event" },
            { "Screen Capture Method", "DirectX" },
            // Sketch builder (Device page): the board's COM port and how the sketch is controlled
            { "Sketch Board Port", "" },
            { "Sketch Control", "COM port" },
            // RP2350 setup (Device page): firmware control, the board, and the USB-A port's D+ pin for "Other board"
            { "RP2350 Control", "COM port" },
            { "RP2350 Board", "Waveshare RP2350-USB-A" },
            { "RP2350 Host Pin", "GPIO 12 (Waveshare)" },
            { "Tracer Position", "Bottom" },
            { "Movement Path", "Cubic Bezier" },
            { "Image Size", "640" },
            // The square captured around the crosshair, resized to the model's size ("Same as the model" or 160-1024)
            { "Scan Size", "Same as the model" },
            { "Target Class", "Best Confidence" },
            { "FOV Style", "Circle" },
            { "Crosshair Style", "Cross" },
            { "Radar Theme", "Whales" },
            { "Radar Overlay Position", "Top right" }
        };

        public static Dictionary<string, dynamic> colorState = new()
        {
            { "FOV Color", "#FF8080FF"},
            { "Detected Player Color", "#FF00FFFF"},
            { "Theme Color", "#FFD7264B" },
            { "FOV Tracking Color", "#FFFFB03B" },
            { "FOV Locked Color", "#FF3DDC84" },
            { "Crosshair Color", "#FF3DDC84" }
        };

        public static Dictionary<string, dynamic> filelocationState = new()
        {
            { "ddxoft DLL Location", ""}
        };
    }
}