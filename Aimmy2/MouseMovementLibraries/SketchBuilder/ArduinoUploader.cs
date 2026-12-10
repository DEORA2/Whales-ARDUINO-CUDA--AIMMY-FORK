using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace Whales2.MouseMovementLibraries.SketchBuilder
{
    /// <summary>
    /// Saves sketches under %LOCALAPPDATA%\Whales\sketches and compiles / uploads them with the Arduino IDE's
    /// command line (Arduino IDE 1.x arduino_debug.exe, or arduino-cli if it's on the PATH or next to IDE 2.x).
    /// </summary>
    internal static class ArduinoUploader
    {
        public const string Fqbn = "arduino:avr:leonardo";

        public static string SketchRoot =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Whales", "sketches");

        /// <summary>Writes the sketch to its own folder (the Arduino tools need folder name == file name). Returns the .ino path.</summary>
        public static string Save(string name, string code)
        {
            string dir = Path.Combine(SketchRoot, name);
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, name + ".ino");
            File.WriteAllText(path, code, new UTF8Encoding(false));
            return path;
        }

        private enum Tool { None, Ide1, Cli }

        private static (Tool tool, string? path) FindTool()
        {
            string? pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
            string? pf = Environment.GetEnvironmentVariable("ProgramFiles");
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            // arduino-cli: on the PATH, or bundled inside Arduino IDE 2.x
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                try
                {
                    string cli = Path.Combine(dir.Trim(), "arduino-cli.exe");
                    if (File.Exists(cli)) return (Tool.Cli, cli);
                }
                catch { }
            }
            foreach (var root in new[] { Path.Combine(local, "Programs", "Arduino IDE"), pf == null ? null : Path.Combine(pf, "Arduino IDE") })
            {
                if (root == null) continue;
                string cli = Path.Combine(root, "resources", "app", "lib", "backend", "resources", "arduino-cli.exe");
                if (File.Exists(cli)) return (Tool.Cli, cli);
            }

            // Arduino IDE 1.x
            foreach (var root in new[] { pf86, pf })
            {
                if (root == null) continue;
                string ide = Path.Combine(root, "Arduino", "arduino_debug.exe");
                if (File.Exists(ide)) return (Tool.Ide1, ide);
            }
            return (Tool.None, null);
        }

        public static bool IsAvailable => FindTool().tool != Tool.None;

        public sealed record Outcome(bool Success, string Output);

        /// <summary>Compiles the sketch for the Leonardo; with a port, also uploads it.</summary>
        public static Task<Outcome> RunAsync(string inoPath, string? uploadPort) => RunAsync(inoPath, uploadPort, Fqbn, null);

        /// <summary>Compiles the sketch for a board; with a port, also uploads it. buildDir keeps the build output
        /// (e.g. the RP2350's .uf2) in a known folder.</summary>
        public static Task<Outcome> RunAsync(string inoPath, string? uploadPort, string fqbn, string? buildDir)
        {
            var (tool, exe) = FindTool();
            if (tool == Tool.None || exe == null)
                return Task.FromResult(new Outcome(false, "No Arduino IDE found. Install the Arduino IDE, or save the sketch and upload it yourself."));

            string build = buildDir == null ? "" : tool == Tool.Ide1 ? $"--pref build.path=\"{buildDir}\" " : $"--output-dir \"{buildDir}\" ";
            string args = tool == Tool.Ide1
                ? (uploadPort == null
                    ? $"--verify --board {fqbn} {build}\"{inoPath}\""
                    : $"--upload --board {fqbn} --port {uploadPort} {build}\"{inoPath}\"")
                : (uploadPort == null
                    ? $"compile --fqbn {fqbn} {build}\"{Path.GetDirectoryName(inoPath)}\""
                    : $"compile --upload --fqbn {fqbn} --port {uploadPort} {build}\"{Path.GetDirectoryName(inoPath)}\"");
            return RunToolAsync(exe, args, TimeSpan.FromMinutes(4));
        }

        /// <summary>Installs a library from the Arduino Library Manager (e.g. "Pico PIO USB").</summary>
        public static Task<Outcome> InstallLibraryAsync(string name)
        {
            var (tool, exe) = FindTool();
            if (tool == Tool.None || exe == null) return Task.FromResult(new Outcome(false, "No Arduino IDE found."));
            return RunToolAsync(exe, tool == Tool.Ide1 ? $"--install-library \"{name}\"" : $"lib install \"{name}\"", TimeSpan.FromMinutes(5));
        }

        /// <summary>Installs a boards package (e.g. "rp2040:rp2040") from a board manager URL.</summary>
        public static Task<Outcome> InstallBoardsAsync(string package, string indexUrl)
        {
            var (tool, exe) = FindTool();
            if (tool == Tool.None || exe == null) return Task.FromResult(new Outcome(false, "No Arduino IDE found."));
            string args = tool == Tool.Ide1
                ? $"--pref boardsmanager.additional.urls={MergeBoardUrls(indexUrl)} --save-prefs --install-boards {package}"
                : $"core install {package} --additional-urls {indexUrl}";
            return RunToolAsync(exe, args, TimeSpan.FromMinutes(15));
        }

        /// <summary>The Arduino IDE 1.x board manager URLs with indexUrl added, so other boards keep working.</summary>
        private static string MergeBoardUrls(string indexUrl)
        {
            var urls = new List<string>();
            try
            {
                string prefs = Path.Combine(Arduino15Dir, "preferences.txt");
                if (File.Exists(prefs))
                    foreach (var line in File.ReadAllLines(prefs))
                        if (line.StartsWith("boardsmanager.additional.urls="))
                            urls.AddRange(line["boardsmanager.additional.urls=".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
            catch { }
            if (!urls.Contains(indexUrl, StringComparer.OrdinalIgnoreCase)) urls.Add(indexUrl);
            return string.Join(",", urls);
        }

        /// <summary>Where the Arduino IDE keeps installed boards packages.</summary>
        public static string Arduino15Dir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Arduino15");

        /// <summary>The sketchbook's libraries folder (from the IDE preferences, else Documents\Arduino\libraries).</summary>
        public static string LibrariesDir
        {
            get
            {
                try
                {
                    string prefs = Path.Combine(Arduino15Dir, "preferences.txt");
                    if (File.Exists(prefs))
                        foreach (var line in File.ReadAllLines(prefs))
                            if (line.StartsWith("sketchbook.path=") && line.Length > "sketchbook.path=".Length)
                                return Path.Combine(line["sketchbook.path=".Length..].Trim(), "libraries");
                }
                catch { }
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Arduino", "libraries");
            }
        }

        private static async Task<Outcome> RunToolAsync(string exe, string args, TimeSpan timeout)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            try
            {
                using var process = Process.Start(psi)!;
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                var exited = process.WaitForExitAsync();
                if (await Task.WhenAny(exited, Task.Delay(timeout)) != exited)
                {
                    try { process.Kill(true); } catch { }
                    return new Outcome(false, $"The Arduino tools took more than {timeout.TotalMinutes:0} minutes and were stopped.");
                }
                string output = (await stdout + "\n" + await stderr).Trim();
                return new Outcome(process.ExitCode == 0, output);
            }
            catch (Exception ex)
            {
                return new Outcome(false, $"Couldn't run the Arduino tools: {ex.Message}");
            }
        }
    }
}
