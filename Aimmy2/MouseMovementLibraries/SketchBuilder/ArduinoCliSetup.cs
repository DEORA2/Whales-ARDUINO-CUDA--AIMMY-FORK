using System;
using System.IO;

namespace Whales2.MouseMovementLibraries.SketchBuilder
{
    /// <summary>
    /// Where Whales 2.6.5 put Arduino's command-line tool (arduino-cli) when it set up the tools itself:
    /// %LOCALAPPDATA%\Whales\arduino-cli, or WHALES_ARDUINO_DIR. Newer versions set up the full Arduino IDE instead
    /// (<see cref="ArduinoIdeSetup"/>); a PC that already has this arduino-cli keeps using it.
    /// </summary>
    internal static class ArduinoCliSetup
    {
        private static string InstallDir =>
            Environment.GetEnvironmentVariable("WHALES_ARDUINO_DIR") is { Length: > 0 } custom
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(custom))
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Whales", "arduino-cli");

        public static string ExePath => Path.Combine(InstallDir, "arduino-cli.exe");
    }
}
