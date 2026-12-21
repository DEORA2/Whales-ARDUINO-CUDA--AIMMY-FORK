using Microsoft.Win32;
using Other;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Vortice.DXGI;

namespace Whales2.Other
{
    /// <summary>What only the running app knows, read on the UI thread before <see cref="BugReport.Collect"/>.</summary>
    /// <param name="ModelFile">The loaded model's file name or path (only its extension goes in the report), or null.</param>
    /// <param name="DpiScale">The main window's DPI scale (1 = 100 %).</param>
    internal sealed record BugReportSnapshot(
        string Engine,
        string? DirectMLAdapter,
        string? CudaError,
        string Device,
        bool DeviceConnected,
        string? CaptureMethod,
        string? ImageSize,
        string? ModelFile,
        bool ModelRunning,
        int DisplayWidth,
        int DisplayHeight,
        int DisplayNumber,
        int DisplayCount,
        double DpiScale,
        string? LastError);

    /// <summary>The report's details, one line each, already worded. Null values are left out.</summary>
    internal sealed record BugReportInfo(
        string Whales,
        string? OnnxRuntime,
        string DotNet,
        string Windows,
        string Engine,
        string? Gpu,
        string? Cpu,
        string? Ram,
        string? NvidiaDriver,
        string? Cuda,
        string? Display,
        string Device,
        string? Capture,
        string? ImageSize,
        string Model,
        string? LastError,
        string? CudaError);

    /// <summary>How the issue is opened: <see cref="Url"/>, and whether the details go on the clipboard because they don't fit in it.</summary>
    internal sealed record BugReportLink(string Url, bool BodyOnClipboard);

    /// <summary>
    /// "Report a bug": gathers versions and PC details (no personal data: paths, the user and PC names are replaced,
    /// the model's name is left out), and builds a GitHub new-issue link with them filled in.
    /// </summary>
    internal static class BugReport
    {
        /// <summary>Longer links aren't reliably passed to the browser by Windows, and GitHub turns very long ones away.</summary>
        public const int MaxUrlLength = 2000;
        private const int MaxErrorLength = 300;

        public const string WhatHappened = "### What happened";
        public const string Steps = "### Steps to reproduce";
        public const string Expected = "### What you expected";

        public static string Title => $"Bug in v{AppInfo.Version} ({AppInfo.Build}): ";

        #region Collect

        /// <summary>
        /// Reads versions and PC details. Slow (registry, DXGI, the CUDA check): run it off the UI thread. Every
        /// detail is read on its own, so one that fails is just left out. Values are redacted by <see cref="BuildBody"/>.
        /// </summary>
        public static BugReportInfo Collect(BugReportSnapshot app)
        {
            string? Try(Func<string?> read)
            {
                try { return read(); }
                catch { return null; }
            }

            string? driver = null, cuda = null;
            bool nvidia = false;
            try { driver = CudaSetup.DriverVersion(out _, out nvidia); } catch { }
            string? nvidiaDriver = driver ?? (nvidia ? "not installed" : "no NVIDIA graphics card");
            if (!AppInfo.IsDirectML)
                cuda = Try(() =>
                {
                    var check = CudaSetup.Check();
                    return (check.Missing.Count > 0 ? $"{check.State}, missing {string.Join(", ", check.Missing)}" : check.State.ToString()) +
                           (check.WrongBuildCudnnDirs.Count > 0 ? $"; cuDNN of another CUDA version in {check.WrongBuildCudnnDirs.Count} folder(s)" : "");
                });

            string engine = app.Engine;
            if (!string.IsNullOrWhiteSpace(app.DirectMLAdapter)) engine += $" on {app.DirectMLAdapter}";

            return new BugReportInfo(
                Whales: $"v{AppInfo.Version}, {AppInfo.Build} build",
                OnnxRuntime: Try(() => UpdateManager.InstalledOrtVersion(UpdateManager.AppDir)) ?? "not found",
                DotNet: RuntimeInformation.FrameworkDescription,
                Windows: Try(WindowsName) ?? RuntimeInformation.OSDescription,
                Engine: engine,
                Gpu: Try(GraphicsCards),
                Cpu: Try(ProcessorName),
                Ram: Try(() => TotalMemory() is ulong bytes ? $"{Math.Round(bytes / (1024.0 * 1024 * 1024))} GB" : null),
                NvidiaDriver: nvidiaDriver,
                Cuda: cuda,
                Display: app.DisplayWidth > 0 && app.DisplayHeight > 0
                    ? $"{app.DisplayWidth}x{app.DisplayHeight}, {Math.Round(app.DpiScale * 100)}% scaling" +
                      (app.DisplayCount > 1 ? $" (display {app.DisplayNumber} of {app.DisplayCount})" : "")
                    : null,
                Device: $"{app.Device}, {(app.DeviceConnected ? "connected" : "not connected")}",
                Capture: app.CaptureMethod,
                ImageSize: app.ImageSize,
                Model: ModelText(app.ModelFile, app.ModelRunning),
                LastError: app.LastError,
                CudaError: app.CudaError);
        }

        /// <summary>Only the model file's extension (its name can say who made it or whose it is).</summary>
        public static string ModelText(string? modelFile, bool running)
        {
            if (string.IsNullOrWhiteSpace(modelFile) || modelFile == "N/A") return "none loaded";
            string ext = Path.GetExtension(modelFile.Trim());
            if (ext.Length is 0 or > 12 || !ext.Skip(1).All(char.IsLetterOrDigit)) ext = "a model";
            return $"{ext} file, {(running ? "running" : "not running")}";
        }

        private static string WindowsName()
        {
            var v = Environment.OSVersion.Version;
            string name = v.Major == 10 && v.Build >= 22000 ? "Windows 11" : v.Major == 10 ? "Windows 10" : $"Windows {v.Major}.{v.Minor}";
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            string? release = key?.GetValue("DisplayVersion") as string;
            int? revision = key?.GetValue("UBR") as int?;
            return $"{name}{(string.IsNullOrWhiteSpace(release) ? "" : " " + release.Trim())} (build {v.Build}{(revision is int r ? "." + r : "")}, " +
                   $"{(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")})";
        }

        private static string? ProcessorName()
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? name = (key?.GetValue("ProcessorNameString") as string)?.Trim();
            return string.IsNullOrEmpty(name) ? null : $"{Regex.Replace(name, @"\s+", " ")}, {Environment.ProcessorCount} threads";
        }

        /// <summary>Every hardware graphics adapter DXGI lists, with its dedicated memory.</summary>
        private static string? GraphicsCards()
        {
            var names = new List<string>();
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; i < 16 && factory.EnumAdapters1(i, out IDXGIAdapter1 adapter).Success; i++)
            {
                using (adapter)
                {
                    var desc = adapter.Description1;
                    if ((desc.Flags & AdapterFlags.Software) != 0) continue;
                    double gb = (ulong)desc.DedicatedVideoMemory / (1024.0 * 1024 * 1024);
                    string name = desc.Description.Trim();
                    names.Add(gb >= 0.5 ? $"{name} ({Math.Round(gb)} GB)" : name);
                }
            }
            return names.Count == 0 ? null : string.Join(" + ", names.Distinct());
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length, MemoryLoad;
            public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

        private static ulong? TotalMemory()
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            return GlobalMemoryStatusEx(ref status) && status.TotalPhys > 0 ? status.TotalPhys : null;
        }

        #endregion

        #region Redact

        /// <summary>Replaces this PC's personal details (folders that hold the user's name, the user and PC names) in a text.</summary>
        public sealed class Redactor
        {
            private readonly List<(Regex Find, string Placeholder)> _rules = new();

            /// <param name="paths">Folders and their placeholders; a longer folder is replaced before one it's inside.</param>
            /// <param name="words">Names replaced wherever they stand as a word (names under 3 letters are left, they'd hit ordinary text).</param>
            public Redactor(IEnumerable<(string? Path, string Placeholder)> paths, IEnumerable<(string? Word, string Placeholder)> words)
            {
                foreach (var (path, placeholder) in paths
                             .Select(p => (Path: p.Path?.Trim().TrimEnd('\\', '/'), p.Placeholder))
                             .Where(p => p.Path is { Length: >= 4 })
                             .OrderByDescending(p => p.Path!.Length))
                {
                    // The same folder written with / instead of \, ending at a separator or where the path ends
                    string pattern = string.Join(@"[\\/]+", path!.Split('\\', '/').Select(Regex.Escape)) + @"(?=$|[\\/\s""'<>|),;:\]])";
                    _rules.Add((new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), placeholder));
                }
                // Model and config file names can say whose they are: after a folder the whole name (it can have
                // spaces), elsewhere the word before the extension
                _rules.Add((new Regex(@"(?<=^|[\\/])[^\\/""'<>|:*?\r\n]+(?=\.(?:onnx|cfg)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "[file]"));
                _rules.Add((new Regex(@"(?<=^|[\s""'(=,;])[^\\/\s""'<>|:*?]+(?=\.(?:onnx|cfg)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "[file]"));
                // Anyone's profile folder that the folders above didn't cover (another account, a short 8.3 name...)
                _rules.Add((new Regex(@"(?<=\b[A-Za-z]:[\\/]+(?:Users|Documents and Settings)[\\/]+)(?!\[user\])[^\\/\s""'<>|:*?]+",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "[user]"));
                foreach (var (word, placeholder) in words.Where(w => w.Word is { Length: >= 3 }).OrderByDescending(w => w.Word!.Length))
                    _rules.Add((new Regex(@"(?<![\p{L}\p{N}_])" + Regex.Escape(word!.Trim()) + @"(?![\p{L}\p{N}_])",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), placeholder));
            }

            public string Redact(string? text)
            {
                if (string.IsNullOrEmpty(text)) return text ?? "";
                foreach (var (find, placeholder) in _rules)
                    text = find.Replace(text, placeholder.Replace("$", "$$"));
                return text;
            }
        }

        /// <summary>The redactor for this PC: the Whales folder, the user's folders, the user name and the PC name.</summary>
        public static Redactor ForThisPc()
        {
            string? Folder(Environment.SpecialFolder folder)
            {
                try { return Environment.GetFolderPath(folder); }
                catch { return null; }
            }
            string? temp = null;
            try { temp = Path.GetTempPath(); } catch { }

            return new Redactor(
                new[]
                {
                    (UpdateManager.AppDir, "[Whales folder]"),
                    (Folder(Environment.SpecialFolder.LocalApplicationData), "%LOCALAPPDATA%"),
                    (Folder(Environment.SpecialFolder.ApplicationData), "%APPDATA%"),
                    (temp, "%TEMP%"),
                    (Folder(Environment.SpecialFolder.Desktop), "[Desktop]"),
                    (Folder(Environment.SpecialFolder.MyDocuments), "[Documents]"),
                    (Folder(Environment.SpecialFolder.UserProfile), "%USERPROFILE%"),
                    ((string?)Environment.GetEnvironmentVariable("OneDrive"), "%OneDrive%"),
                },
                new[]
                {
                    ((string?)Environment.UserName, "[user]"),
                    ((string?)Environment.MachineName, "[pc]"),
                    ((string?)Environment.UserDomainName, "[domain]"),
                });
        }

        /// <summary>A text with this PC's personal details replaced (see <see cref="ForThisPc"/>).</summary>
        public static string Redact(string? text) => ForThisPc().Redact(text);

        /// <summary>The first line of an error, redacted and kept short.</summary>
        public static string? ShortError(string? error, Redactor redactor)
        {
            if (string.IsNullOrWhiteSpace(error)) return null;
            string line = error.Replace("\r", "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
            line = redactor.Redact(line);
            return line.Length > MaxErrorLength ? line[..MaxErrorLength] + "…" : line;
        }

        #endregion

        #region Issue

        /// <summary>The issue text: empty headings for the user to fill in, then the details, folded.</summary>
        public static string BuildBody(BugReportInfo info, Redactor redactor)
        {
            var details = new List<(string Label, string? Value)>
            {
                ("Whales", info.Whales),
                ("ONNX Runtime", info.OnnxRuntime),
                (".NET", info.DotNet),
                ("Windows", info.Windows),
                ("Engine", info.Engine),
                ("GPU", info.Gpu),
                ("CPU", info.Cpu),
                ("RAM", info.Ram),
                ("NVIDIA driver", info.NvidiaDriver),
                ("CUDA", info.Cuda),
                ("Display", info.Display),
                ("Device", info.Device),
                ("Capture", info.Capture),
                ("Image size", info.ImageSize),
                ("Model", info.Model),
            };

            var body = new StringBuilder();
            body.Append(WhatHappened).Append("\n\n\n");
            body.Append(Steps).Append("\n\n\n");
            body.Append(Expected).Append("\n\n\n");
            body.Append("<details>\n<summary>Version and PC details</summary>\n\n");
            foreach (var (label, value) in details)
                if (!string.IsNullOrWhiteSpace(value)) body.Append("- ").Append(label).Append(": ").Append(Plain(redactor.Redact(value))).Append('\n');
            if (ShortError(info.LastError, redactor) is { } last) body.Append("- Last error: ").Append(Code(last)).Append('\n');
            if (ShortError(info.CudaError, redactor) is { } cuda) body.Append("- CUDA error: ").Append(Code(cuda)).Append('\n');
            body.Append("\n</details>\n");
            return body.ToString();
        }

        /// <summary>A value as text: GitHub would read "&lt;...&gt;" as HTML and hide it.</summary>
        private static string Plain(string value) => value.Replace("\r", " ").Replace("\n", " ").Replace("<", "‹").Replace(">", "›");

        /// <summary>A code span that survives backticks in the text.</summary>
        private static string Code(string value)
        {
            value = value.Replace("\r", " ").Replace("\n", " ");
            int longest = 0, run = 0;
            foreach (char c in value) longest = Math.Max(longest, run = c == '`' ? run + 1 : 0);
            string fence = new('`', longest + 1);
            return fence + (value.StartsWith('`') || value.EndsWith('`') ? " " + value + " " : value) + fence;
        }

        public static string NewIssueUrl(string title, string body) =>
            $"{AppInfo.RepoUrl}/issues/new?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(body)}";

        /// <summary>The text that goes in the link instead when the details don't fit: it asks to paste them.</summary>
        public const string PasteBody = "Whales copied the details of this report to your clipboard. Select this line and paste them here (Ctrl+V), then fill them in.\n";

        /// <summary>
        /// The link to open. When the whole report makes it longer than <paramref name="maxLength"/>, the link only
        /// asks to paste, and the report goes on the clipboard instead.
        /// </summary>
        public static BugReportLink Link(string title, string body, int maxLength = MaxUrlLength)
        {
            string full = NewIssueUrl(title, body);
            return full.Length <= maxLength ? new BugReportLink(full, false) : new BugReportLink(NewIssueUrl(title, PasteBody), true);
        }

        #endregion
    }
}
