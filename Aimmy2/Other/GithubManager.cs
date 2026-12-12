using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace Whales2.Other
{
    /// <summary>The latest release: its tag, page and attached files.</summary>
    public record LatestRelease(string Tag, string PageUrl, List<ReleaseAsset> Assets);

    /// <summary>A file in a repository folder, with its size in bytes.</summary>
    public record RepoFile(string Name, long Size);

    public class GithubManager : IDisposable
    {
        private readonly HttpClient httpClient;

        public GithubManager()
        {
            httpClient = new HttpClient();
            httpClient.DefaultRequestHeaders.Add("User-Agent", "Whales2");
            httpClient.DefaultRequestHeaders.Add("Accept", "application/vnd.github.v3+json");
        }

        public async Task<(string tagName, string downloadUrl)> GetLatestReleaseInfo(string owner, string repo)
        {
            string apiUrl = $"https://api.github.com/repos/{owner}/{repo}/releases/latest";

            using var response = await httpClient.GetAsync(apiUrl);
            response.EnsureSuccessStatusCode();

            var content = await response.Content.ReadAsStringAsync();
            var data = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(content);

            string tagName = data["tag_name"].ToString() ?? throw new InvalidOperationException("Tag name is missing in the response");
            string downloadUrl = ((JsonElement)data["assets"]).EnumerateArray().First().GetProperty("browser_download_url").ToString();

            return (tagName, downloadUrl);
        }

        /// <summary>The latest release's tag, page and downloadable files.</summary>
        public async Task<LatestRelease> GetLatestRelease(string owner, string repo)
        {
            using var response = await httpClient.GetAsync($"https://api.github.com/repos/{owner}/{repo}/releases/latest");
            response.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            string tagName = root.GetProperty("tag_name").GetString() ?? throw new InvalidOperationException("The release has no tag");
            string page = root.TryGetProperty("html_url", out var url) && url.ValueKind == JsonValueKind.String ? url.GetString() ?? "" : "";

            var assets = new List<ReleaseAsset>();
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                string? digest = asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                assets.Add(new ReleaseAsset(
                    asset.GetProperty("name").GetString() ?? "",
                    asset.GetProperty("browser_download_url").GetString() ?? "",
                    asset.GetProperty("size").GetInt64(),
                    digest));
            }
            return new LatestRelease(tagName, page, assets);
        }

        private static readonly TimeSpan ReleasesTimeout = TimeSpan.FromSeconds(12);
        // Unauthenticated calls share 60 an hour per IP (the update check, the Aimmy lists, the website): after a
        // "limit used up" answer, nothing asks again before GitHub's reset time
        private static DateTime _releasesBlockedUntilUtc;

        /// <summary>
        /// Every published release (drafts left out), newest first. Uses the copy in <paramref name="cachePath"/>
        /// while it's younger than <paramref name="maxAge"/> (unless <paramref name="force"/>); otherwise asks GitHub
        /// with the copy's ETag, so an unchanged list costs nothing against the rate limit. When GitHub can't be
        /// reached or the limit is used up, returns the saved copy with a warning; throws only without a copy.
        /// </summary>
        public async Task<ReleaseList> GetReleasesAsync(string owner, string repo, string cachePath, TimeSpan maxAge, bool force = false,
            CancellationToken token = default)
        {
            var cache = ReleaseCache.Load(cachePath);
            var now = DateTime.UtcNow;
            if (cache != null && !force && ReleaseCache.IsFresh(cache, now, maxAge))
                return new ReleaseList(cache.Releases, cache.FetchedUtc, null);

            string? problem = null;
            if (now < _releasesBlockedUntilUtc)
                problem = RateLimitText(_releasesBlockedUntilUtc);
            else
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(ReleasesTimeout);
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{owner}/{repo}/releases?per_page=100");
                    if (cache?.ETag is { Length: > 0 } etag) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
                    using var response = await httpClient.SendAsync(request, timeout.Token);

                    if (response.StatusCode == System.Net.HttpStatusCode.NotModified && cache != null)
                    {
                        ReleaseCache.TrySave(cachePath, cache with { FetchedUtc = now });
                        return new ReleaseList(cache.Releases, now, null);
                    }

                    string? Header(string name) => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
                    var blockedUntil = ReleaseNotesParser.RateLimitReset((int)response.StatusCode, Header("x-ratelimit-remaining"), Header("x-ratelimit-reset"), now);
                    if (blockedUntil is DateTime until)
                    {
                        _releasesBlockedUntilUtc = until;
                        problem = RateLimitText(until);
                    }
                    else if (!response.IsSuccessStatusCode)
                        problem = $"GitHub answered {(int)response.StatusCode} ({response.ReasonPhrase}).";
                    else
                    {
                        var releases = ReleaseNotesParser.Parse(await response.Content.ReadAsStringAsync(timeout.Token), AppInfo.RepoUrl);
                        ReleaseCache.TrySave(cachePath, new ReleaseCache(response.Headers.ETag?.ToString(), now, releases));
                        return new ReleaseList(releases, now, null);
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    problem = $"GitHub didn't answer within {ReleasesTimeout.TotalSeconds:0} seconds.";
                }
                catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or IOException)
                {
                    problem = ex is System.Text.Json.JsonException ? "GitHub's answer couldn't be read." : ex.Message;
                }
            }

            if (cache != null) return new ReleaseList(cache.Releases, cache.FetchedUtc, problem);
            throw new HttpRequestException(problem);
        }

        private static string RateLimitText(DateTime untilUtc) =>
            $"GitHub's limit of requests for this hour is used up. Try again after {untilUtc.ToLocalTime():HH:mm}.";

        /// <summary>The files (not folders) of a GitHub contents API folder listing.</summary>
        public async Task<List<RepoFile>> ListFolderFilesAsync(string url)
        {
            using var response = await httpClient.GetAsync(url);
            response.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("GitHub's folder listing isn't a list.");

            var files = new List<RepoFile>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "file" &&
                    item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
                    item.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out long bytes))
                {
                    files.Add(new RepoFile(name.GetString() ?? "", bytes));
                }
            }
            return files;
        }

        public void Dispose()
        {
            httpClient.Dispose();
        }
    }
}