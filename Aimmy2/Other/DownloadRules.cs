using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Whales2.Other
{
    internal enum DownloadKind { Model, Config }

    /// <summary>
    /// What Whales downloads from the Aimmy repository tabs: plain .onnx and .cfg file names, sane sizes, and only from
    /// GitHub over https.
    /// </summary>
    internal static class DownloadRules
    {
        public const long MaxModelBytes = 512L * 1024 * 1024;
        public const long MaxConfigBytes = 256 * 1024;
        public const int MaxFileNameLength = 120;

        /// <summary>
        /// Where files may be downloaded from: GitHub pages and raw files, and the hosts GitHub redirects downloads to.
        /// Checked for every redirect too.
        /// </summary>
        public static readonly IReadOnlyList<string> AllowedHosts = new[]
        {
            "github.com",
            "raw.githubusercontent.com",
            "objects.githubusercontent.com",
            "release-assets.githubusercontent.com",
        };

        private static readonly Regex ReservedName =
            new(@"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static string ExtensionFor(DownloadKind kind) => kind == DownloadKind.Model ? ".onnx" : ".cfg";

        public static long MaxBytes(DownloadKind kind) => kind == DownloadKind.Model ? MaxModelBytes : MaxConfigBytes;

        /// <summary>https on the default port, no user name, and a host from <see cref="AllowedHosts"/>.</summary>
        public static bool IsAllowedUrl(Uri? url) =>
            url is { IsAbsoluteUri: true } &&
            url.Scheme == Uri.UriSchemeHttps &&
            url.IsDefaultPort &&
            string.IsNullOrEmpty(url.UserInfo) &&
            AllowedHosts.Contains(url.Host, StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// A plain file name Windows can save in one folder: no folder parts, no characters Windows refuses, no
        /// device names (CON, NUL, COM1...), no trailing dot or space.
        /// </summary>
        public static bool IsSafeFileName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > MaxFileNameLength) return false;
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\')) return false;
            if (name != name.Trim() || name.EndsWith('.')) return false;
            if (name is "." or ".." || ReservedName.IsMatch(name)) return false;
            return !string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name));
        }

        /// <summary>A safe file name with the extension that belongs to <paramref name="kind"/>.</summary>
        public static bool IsFileFor(string? name, DownloadKind kind) =>
            IsSafeFileName(name) && name!.EndsWith(ExtensionFor(kind), StringComparison.OrdinalIgnoreCase) &&
            name.Length > ExtensionFor(kind).Length;

        /// <summary>One line of display text: control characters and runs of white space become one space, cut to <paramref name="max"/> characters.</summary>
        internal static string Clean(string? text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder(Math.Min(text.Length, max + 1));
            bool space = false;
            foreach (char ch in text)
            {
                if (char.IsWhiteSpace(ch) || char.IsControl(ch) || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format)
                {
                    space = sb.Length > 0;
                    continue;
                }
                if (space) { sb.Append(' '); space = false; }
                sb.Append(ch);
                if (sb.Length >= max) break;
            }
            string cleaned = sb.ToString();
            // Don't leave half of a surrogate pair at the cut
            if (cleaned.Length > 0 && char.IsHighSurrogate(cleaned[^1])) cleaned = cleaned[..^1];
            return cleaned;
        }
    }
}
