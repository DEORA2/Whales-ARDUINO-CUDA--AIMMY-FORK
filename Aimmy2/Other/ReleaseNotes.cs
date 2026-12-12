using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Whales2.Other
{
    /// <summary>One published release: its tag, title, notes (Markdown) and page.</summary>
    public sealed record ReleaseNotes(string Tag, string Name, string Body, DateTimeOffset? PublishedAt, bool Prerelease, string PageUrl)
    {
        /// <summary>The tag without its "v" ("2.6.6").</summary>
        [JsonIgnore]
        public string Version => Tag.Trim().TrimStart('v', 'V');

        /// <summary>The tag as a version, or null for tags that aren't one (e.g. "release").</summary>
        [JsonIgnore]
        public Version? ParsedVersion => System.Version.TryParse(Version, out var v) ? v : null;

        /// <summary>The title without its "v2.6.6: " prefix.</summary>
        [JsonIgnore]
        public string Summary => ReleaseNotesParser.Summary(Name, Tag);
    }

    /// <summary>The release list as it was last fetched. <see cref="Warning"/> says why it may be out of date.</summary>
    public sealed record ReleaseList(IReadOnlyList<ReleaseNotes> Releases, DateTime FetchedUtc, string? Warning);

    /// <summary>bin\releases.json: the last answer from GitHub, with its ETag so an unchanged list can be checked for free.</summary>
    public sealed record ReleaseCache(string? ETag, DateTime FetchedUtc, List<ReleaseNotes> Releases)
    {
        private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

        public static bool IsFresh(ReleaseCache cache, DateTime nowUtc, TimeSpan maxAge) =>
            nowUtc >= cache.FetchedUtc && nowUtc - cache.FetchedUtc < maxAge;

        public static ReleaseCache? Load(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var cache = JsonSerializer.Deserialize<ReleaseCache>(File.ReadAllText(path), Json);
                return cache?.Releases == null ? null : cache;
            }
            catch
            {
                return null;
            }
        }

        public static void TrySave(string path, ReleaseCache cache)
        {
            try
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string temp = path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(cache, Json));
                File.Move(temp, path, overwrite: true);
            }
            catch { }
        }
    }

    public static class ReleaseNotesParser
    {
        private static readonly Regex TitlePrefix = new(@"^\s*v?(?<v>\d+(?:\.\d+)*)\s*[:\-–—]\s*", RegexOptions.CultureInvariant);
        // The website's rule (site.js parseVersion): "v2.6.6" or "2.6.6", nothing else
        private static readonly Regex VersionTag = new(@"^v?\d+(?:\.\d+)*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>
        /// A tag that is a Whales version. Other releases in the repository aren't Whales releases: the community
        /// list keeps its files in a pre-release tagged "community", and the first upload was tagged "release".
        /// </summary>
        public static bool IsVersionTag(string? tag) => tag != null && VersionTag.IsMatch(tag.Trim());

        /// <summary>Only the Whales releases (version tags); also for a list saved before they were filtered.</summary>
        public static List<ReleaseNotes> WhalesReleases(IEnumerable<ReleaseNotes> releases) => releases.Where(r => IsVersionTag(r.Tag)).ToList();

        /// <summary>
        /// The Whales releases in a GitHub /releases answer, newest first: drafts and tags that aren't a version
        /// (<see cref="IsVersionTag"/>) are left out. Release pages that aren't on github.com are dropped from the
        /// entries (the page link falls back to the tag's page).
        /// </summary>
        public static List<ReleaseNotes> Parse(string json, string repoUrl)
        {
            var list = new List<ReleaseNotes>();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("GitHub's answer isn't a list of releases.");

            foreach (var release in doc.RootElement.EnumerateArray())
            {
                if (release.ValueKind != JsonValueKind.Object) continue;
                if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
                string? tag = String(release, "tag_name");
                if (string.IsNullOrWhiteSpace(tag) || !IsVersionTag(tag)) continue;

                DateTimeOffset? published = null;
                if (String(release, "published_at") is { } date &&
                    DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                    published = parsed;

                string page = String(release, "html_url") ?? "";
                if (!(Uri.TryCreate(page, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
                      (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase))))
                    page = $"{repoUrl}/releases/tag/{Uri.EscapeDataString(tag)}";

                list.Add(new ReleaseNotes(
                    tag.Trim(),
                    String(release, "name") is { Length: > 0 } name ? name.Trim() : tag.Trim(),
                    String(release, "body") ?? "",
                    published,
                    release.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True,
                    page));
            }
            return Sorted(list);
        }

        /// <summary>Newest first: by publish date, then by version.</summary>
        public static List<ReleaseNotes> Sorted(IEnumerable<ReleaseNotes> releases) =>
            releases.OrderByDescending(r => r.PublishedAt ?? DateTimeOffset.MinValue)
                    .ThenByDescending(r => r.ParsedVersion ?? new Version(0, 0))
                    .ToList();

        private static string? String(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        /// <summary>"v2.6.6: Set it all up…" → "Set it all up…"; "v2.5.4 - New logo" → "New logo". A title that is only the version gives "".</summary>
        public static string Summary(string name, string tag)
        {
            string title = (name ?? "").Trim();
            var match = TitlePrefix.Match(title);
            if (match.Success && string.Equals(match.Groups["v"].Value, tag.Trim().TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase))
                return title[match.Length..].Trim();
            return string.Equals(title.TrimStart('v', 'V'), tag.Trim().TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase) ? "" : title;
        }

        /// <summary>The newest release that isn't a pre-release, by version (tags that aren't versions never count).</summary>
        public static ReleaseNotes? Latest(IEnumerable<ReleaseNotes> releases) =>
            releases.Where(r => !r.Prerelease && r.ParsedVersion != null).OrderByDescending(r => r.ParsedVersion).FirstOrDefault();

        /// <summary>The release of a version ("2.6.6" or "v2.6.6"), or null.</summary>
        public static ReleaseNotes? Find(IEnumerable<ReleaseNotes> releases, string version)
        {
            string wanted = version.Trim().TrimStart('v', 'V');
            bool parsed = System.Version.TryParse(wanted, out var v);
            return releases.FirstOrDefault(r => parsed && r.ParsedVersion is { } rv ? rv == v : string.Equals(r.Version, wanted, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// When GitHub's rate limit ran out (403 or 429 with no requests left, or 429), the time to ask again; null
        /// when the answer isn't about the rate limit. Uses GitHub's reset time (x-ratelimit-reset, Unix seconds),
        /// kept within a minute to an hour from now; 15 minutes when it doesn't say.
        /// </summary>
        public static DateTime? RateLimitReset(int status, string? remaining, string? reset, DateTime nowUtc)
        {
            bool limited = status == 429 || status == 403 && remaining?.Trim() == "0";
            if (!limited) return null;
            if (long.TryParse(reset?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds) && seconds > 0 &&
                seconds < DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            {
                var at = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
                if (at < nowUtc.AddMinutes(1)) return nowUtc.AddMinutes(1);
                return at > nowUtc.AddHours(1) ? nowUtc.AddHours(1) : at;
            }
            return nowUtc.AddMinutes(15);
        }
    }
}
