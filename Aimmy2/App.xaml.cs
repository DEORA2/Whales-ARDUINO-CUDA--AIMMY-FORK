using Whales2.Theme;
using Class;
using System.IO;
using System.Runtime.InteropServices;
using Whales2.Other;
using System.Windows;

namespace Whales2
{
    public partial class App : Application
    {
        // Force 1ms system timer resolution. Without this, the default 15.6ms Windows
        // timer gates every Task.Delay / async continuation on the UI thread, pinning
        // the AI loop to ~64 fps when the mouse is idle. Mouse movement implicitly
        // raises the resolution — which is why fps jumped to 120+ only while moving.
        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint TimeBeginPeriod(uint uMilliseconds);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint TimeEndPeriod(uint uMilliseconds);

        private const uint TimerResolutionMs = 1;

        protected override void OnStartup(StartupEventArgs e)
        {
            TimeBeginPeriod(TimerResolutionMs);

            // Initialize the application theme from saved settings
            InitializeTheme();

            // Nothing may close the app while only the start-up window is open
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = StartAsync();
        }

        /// <summary>
        /// Plays the start-up animation (StartupWindow), then opens the main window. The animation stays on the
        /// finished logo until the main window has drawn, then fades out. Without Windows' animation effects, or if
        /// the animation fails, the main window opens straight away.
        /// </summary>
        private async Task StartAsync()
        {
            StartupWindow? splash = null;
            try
            {
                if (SystemParameters.ClientAreaAnimation)
                {
                    splash = new StartupWindow();
                    // With StreamGuard on, the start-up window is hidden from screen capture like the rest of Whales
                    if (SavedToggle("StreamGuard")) StreamGuardManager.ApplyStreamGuardToAllWindows(true);
                    splash.Show();
                    await splash.PlayIntroAsync();
                }
            }
            catch
            {
                try { splash?.Close(); } catch { }
                splash = null;
            }

            try
            {
                var mainWindow = new MainWindow();
                MainWindow = mainWindow;
                if (splash != null)
                {
                    var shown = splash;
                    EventHandler? onRendered = null;
                    onRendered = (_, _) =>
                    {
                        mainWindow.ContentRendered -= onRendered;
                        shown.FadeOutAndClose();
                    };
                    mainWindow.ContentRendered += onRendered;
                    // In case the main window never draws
                    _ = Task.Delay(TimeSpan.FromSeconds(15)).ContinueWith(_ => shown.Dispatcher.BeginInvoke(new Action(shown.FadeOutAndClose)));
                }
                mainWindow.Show();
#if !DEBUG
                ShutdownMode = ShutdownMode.OnMainWindowClose;
#endif
            }
            catch (Exception ex)
            {
                try { splash?.Close(); } catch { }
                MessageBox.Show($"Whales couldn't start: {ex.Message}", "Whales", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown();
            }
        }

        /// <summary>A saved on/off setting (bin\toggles.cfg), read without creating the file; false if it can't be read.</summary>
        private static bool SavedToggle(string key)
        {
            try
            {
                const string path = "bin\\toggles.cfg";
                if (!File.Exists(path)) return false;
                return Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path)).Value<bool?>(key) == true;
            }
            catch
            {
                return false;
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            TimeEndPeriod(TimerResolutionMs);
            base.OnExit(e);
        }

        private void InitializeTheme()
        {
            try
            {
                // Load the color state configuration
                var colorState = new Dictionary<string, dynamic>
                {
                    { "Theme Color", "#FFD7264B" }
                };

                // Load saved colors
                SaveDictionary.LoadJSON(colorState, "bin\\colors.cfg");

                // Apply theme color if found
                if (colorState.TryGetValue("Theme Color", out var themeColor) && themeColor is string colorString)
                {
                    ThemeManager.SetThemeColor(colorString);
                }
                else
                {
                    // Use default purple if no saved color
                    ThemeManager.SetThemeColor("#FFD7264B");
                }
            }
            catch (Exception ex)
            {
                // Log error and use default color
                ThemeManager.SetThemeColor("#FFD7264B");
            }
        }
    }
}