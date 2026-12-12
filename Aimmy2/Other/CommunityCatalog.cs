using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Whales2.Other
{
    internal enum CatalogKind { Model, Config }

    /// <summary>
    /// One checked file of the community catalog. <see cref="NeedsNewerApp"/> is set when its minAppVersion is above
    /// this Whales; <see cref="ImageSize"/>, <see cref="Classes"/> and <see cref="ModelId"/> are only information.
    /// </summary>
    internal sealed record CatalogEntry(
        string Id,
        CatalogKind Kind,
        string File,
        string Title,
        string Game,
        string Author,
        string Description,
        long Size,
        string Sha256,
        Uri Url,
        string? MinAppVersion,
        bool NeedsNewerApp,
        int? ImageSize,
        bool DynamicImageSize,
        IReadOnlyList<string> Classes,
        string? ModelId);

    /// <summary>
    /// The usable entries of a catalog. <see cref="Skipped"/> says which entries failed the checks and why;
    /// <see cref="Error"/> is set when the catalog as a whole can't be used (then there are no entries).
    /// </summary>
    internal sealed record CatalogParseResult(
        IReadOnlyList<CatalogEntry> Entries,
        IReadOnlyList<string> Skipped,
        string? Error,
        bool SchemaTooNew,
        DateTimeOffset? Updated)
    {
        public static CatalogParseResult Failed(string error, bool schemaTooNew = false) =>
            new(Array.Empty<CatalogEntry>(), Array.Empty<string>(), error, schemaTooNew, null);
    }

    /// <summary>
    /// The community catalog (community/catalog.json on the repository's "community" branch): reading it and checking
    /// every entry before Whales shows or downloads anything from it. Unknown fields are ignored, so newer catalogs
    /// keep working in this version as long as their schema number stays the same.
    /// </summary>
    internal static class CommunityCatalog
    {
        public const int SupportedSchema = 1;

        public const long MaxModelBytes = 512L * 1024 * 1024;
        public const long MaxConfigBytes = 256 * 1024;
        public const int MaxCatalogBytes = 2 * 1024 * 1024;
        public const int MaxEntries = 2000;
        public const int MaxFileNameLength = 120;

        /// <summary>
        /// Where catalog files may be downloaded from: GitHub pages and raw files, and the hosts GitHub redirects
        /// release downloads to. Checked for every redirect too.
        /// </summary>
        public static readonly IReadOnlyList<string> AllowedHosts = new[]
        {
            "github.com",
            "raw.githubusercontent.com",
            "objects.githubusercontent.com",
            "release-assets.githubusercontent.com",
        };

        private static readonly Regex IdPattern = new("^[a-z0-9][a-z0-9-]{0,63}$", RegexOptions.CultureInvariant);
        private static readonly Regex VersionPattern = new(@"^\d{1,5}(\.\d{1,5}){0,3}$", RegexOptions.CultureInvariant);
        private static readonly Regex ReservedName =
            new(@"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static string ExtensionFor(CatalogKind kind) => kind == CatalogKind.Model ? ".onnx" : ".cfg";

        public static long MaxBytes(CatalogKind kind) => kind == CatalogKind.Model ? MaxModelBytes : MaxConfigBytes;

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
        public static bool IsFileFor(string? name, CatalogKind kind) =>
            IsSafeFileName(name) && name!.EndsWith(ExtensionFor(kind), StringComparison.OrdinalIgnoreCase) &&
            name.Length > ExtensionFor(kind).Length;

        public static bool IsSha256(string? hex) => hex is { Length: 64 } && hex.All(Uri.IsHexDigit);

        public static bool TryParseVersion(string? text, out Version version)
        {
            version = new Version(0, 0);
            text = text?.Trim().TrimStart('v', 'V');
            if (text == null || !VersionPattern.IsMatch(text)) return false;
            // Version needs at least two parts
            if (!Version.TryParse(text.Contains('.') ? text : text + ".0", out var parsed)) return false;
            version = parsed;
            return true;
        }

        /// <summary>True when <paramref name="appVersion"/> is <paramref name="minVersion"/> or newer. Missing parts count as 0.</summary>
        public static bool MeetsVersion(string appVersion, string minVersion)
        {
            if (!TryParseVersion(minVersion, out var min)) return false;
            if (!TryParseVersion(appVersion, out var app)) return false;
            return Normalize(app).CompareTo(Normalize(min)) >= 0;

            static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
        }

        public static CatalogParseResult Parse(string json, string appVersion)
        {
            if (string.IsNullOrWhiteSpace(json)) return CatalogParseResult.Failed("The community list is empty.");
            if (Encoding.UTF8.GetByteCount(json) > MaxCatalogBytes) return CatalogParseResult.Failed("The community list is too big to be real.");

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            }
            catch (JsonException)
            {
                return CatalogParseResult.Failed("The community list couldn't be read (it isn't valid JSON).");
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !Whole(root, "schema", out long schema) || schema < 1)
                    return CatalogParseResult.Failed("This isn't a Whales community list.");
                if (schema > SupportedSchema)
                    return CatalogParseResult.Failed("The community list needs a newer Whales. Update Whales to see it.", schemaTooNew: true);
                if (!root.TryGetProperty("entries", out var entriesElement) || entriesElement.ValueKind != JsonValueKind.Array)
                    return CatalogParseResult.Failed("The community list has no entries list.");

                DateTimeOffset? updated = root.TryGetProperty("updated", out var u) && u.ValueKind == JsonValueKind.String &&
                                          DateTimeOffset.TryParse(u.GetString(), out var when) ? when : null;

                var entries = new List<CatalogEntry>();
                var skipped = new List<string>();
                var ids = new HashSet<string>(StringComparer.Ordinal);
                var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                int index = 0;
                foreach (var element in entriesElement.EnumerateArray())
                {
                    if (index >= MaxEntries)
                    {
                        skipped.Add($"Entries after the first {MaxEntries} were left out.");
                        break;
                    }

                    string label = $"#{index + 1}";
                    if (element.ValueKind == JsonValueKind.Object && Text(element, "id") is { } rawId && IdPattern.IsMatch(rawId))
                        label = rawId;
                    index++;

                    string? problem = ReadEntry(element, appVersion, out var entry);
                    if (problem == null && !ids.Add(entry!.Id)) problem = "another entry has the same id";
                    if (problem == null && !files.Add(entry!.Kind + "/" + entry.File)) problem = "another entry has the same file name";

                    if (problem != null) skipped.Add($"{label}: {problem}");
                    else entries.Add(entry!);
                }

                return new CatalogParseResult(entries, skipped, null, false, updated);
            }
        }

        /// <summary>Checks one entry. Returns why it can't be used, or null with the entry.</summary>
        private static string? ReadEntry(JsonElement e, string appVersion, out CatalogEntry? entry)
        {
            entry = null;
            if (e.ValueKind != JsonValueKind.Object) return "not an object";

            string? id = Text(e, "id");
            if (id == null || !IdPattern.IsMatch(id)) return "id must be 1-64 lowercase letters, digits or dashes";

            CatalogKind kind;
            switch (Text(e, "kind")?.ToLowerInvariant())
            {
                case "model": kind = CatalogKind.Model; break;
                case "config": kind = CatalogKind.Config; break;
                default: return "kind must be \"model\" or \"config\"";
            }

            string? file = Text(e, "file");
            if (!IsFileFor(file, kind)) return $"file must be a plain {ExtensionFor(kind)} file name";

            string title = Clean(Text(e, "title"), 80);
            if (title.Length == 0) return "no title";
            string game = Clean(Text(e, "game"), 60);
            if (game.Length == 0) return "no game";

            if (!Whole(e, "size", out long size) || size <= 0 || size > MaxBytes(kind))
                return $"size must be between 1 byte and {MaxBytes(kind) / (1024 * 1024.0):0.##} MB";

            string? sha = Text(e, "sha256");
            if (!IsSha256(sha)) return "sha256 must be 64 hex characters";

            if (!Uri.TryCreate(Text(e, "url"), UriKind.Absolute, out var url) || !IsAllowedUrl(url))
                return "url must be an https GitHub address";

            string? minVersion = Text(e, "minAppVersion");
            if (minVersion != null && !TryParseVersion(minVersion, out _)) return "minAppVersion isn't a version like 2.6.7";

            int? imageSize = null;
            bool dynamic = false;
            var classes = new List<string>();
            if (kind == CatalogKind.Model && e.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.Object)
            {
                if (Whole(model, "imageSize", out long px) && px is >= 32 and <= 4096 && px % 32 == 0)
                    imageSize = (int)px;
                dynamic = model.TryGetProperty("dynamic", out var d) && d.ValueKind == JsonValueKind.True;
                if (model.TryGetProperty("classes", out var c) && c.ValueKind == JsonValueKind.Array)
                {
                    foreach (var name in c.EnumerateArray())
                    {
                        if (classes.Count >= 80) break;
                        if (name.ValueKind != JsonValueKind.String) continue;
                        string cleaned = Clean(name.GetString(), 40);
                        if (cleaned.Length > 0) classes.Add(cleaned);
                    }
                }
            }

            string? modelId = null;
            if (kind == CatalogKind.Config && e.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object &&
                Text(config, "modelId") is { } mid && IdPattern.IsMatch(mid))
                modelId = mid;

            entry = new CatalogEntry(
                id, kind, file!, title, game,
                Clean(Text(e, "author"), 60),
                Clean(Text(e, "description"), 600),
                size, sha!.ToLowerInvariant(), url!,
                minVersion?.Trim(),
                minVersion != null && !MeetsVersion(appVersion, minVersion),
                imageSize, dynamic, classes, modelId);
            return null;
        }

        /// <summary>Entries of <paramref name="kind"/> (null: both) for <paramref name="game"/> (null or empty: any) whose text contains every word of <paramref name="query"/>.</summary>
        public static IEnumerable<CatalogEntry> Filter(IEnumerable<CatalogEntry> entries, CatalogKind? kind, string? game, string? query)
        {
            var words = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return entries.Where(e =>
                (kind == null || e.Kind == kind) &&
                (string.IsNullOrEmpty(game) || string.Equals(e.Game, game, StringComparison.OrdinalIgnoreCase)) &&
                words.All(w => Matches(e, w)));

            static bool Matches(CatalogEntry e, string word) =>
                e.Title.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                e.Game.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                e.Author.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                e.Description.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                e.File.Contains(word, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Every game in the catalog once (ignoring case), A to Z.</summary>
        public static List<string> Games(IEnumerable<CatalogEntry> entries) =>
            entries.GroupBy(e => e.Game, StringComparer.OrdinalIgnoreCase)
                   .Select(g => g.First().Game)
                   .OrderBy(g => g, StringComparer.OrdinalIgnoreCase)
                   .ToList();

        /// <summary>A whole JSON number (not text, not a fraction).</summary>
        private static bool Whole(JsonElement e, string name, out long value)
        {
            value = 0;
            return e.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value);
        }

        private static string? Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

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
