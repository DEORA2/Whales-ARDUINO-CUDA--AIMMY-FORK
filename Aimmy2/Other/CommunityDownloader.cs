using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Whales2.Other
{
    /// <summary>
    /// A file to fetch into <see cref="Folder"/> (bin\models or bin\configs). <see cref="Size"/> and
    /// <see cref="Sha256"/> are checked when given; configs are cleaned with <see cref="ConfigRules"/>. When
    /// <see cref="FileName"/> is taken, the result is <see cref="DownloadStatus.AlreadyThere"/>, or with
    /// <see cref="SaveUnderFreeName"/> the file is saved as "&lt;name&gt; (community).ext" instead.
    /// </summary>
    internal sealed record CommunityDownload(
        Uri Url,
        string FileName,
        CatalogKind Kind,
        string Folder,
        long? Size,
        string? Sha256,
        ConfigImportRules? ConfigRules,
        bool SaveUnderFreeName = false);

    internal enum DownloadStatus { Done, AlreadyThere, Failed, Cancelled }

    internal sealed record CommunityDownloadResult(DownloadStatus Status, string Message, string? Path = null);

    internal enum CatalogSource { Network, Cache, StaleCache }

    /// <summary>
    /// The catalog Whales got: from GitHub, from the saved copy while it is fresh, or from an expired saved copy when
    /// GitHub couldn't be reached (<see cref="Error"/> says why). <see cref="NotPublished"/>: GitHub has no catalog yet.
    /// </summary>
    internal sealed record CatalogLoad(CatalogParseResult? Result, CatalogSource Source, DateTime? SavedUtc, bool NotPublished, string? Error);

    /// <summary>
    /// Downloads for the Community and Aimmy tabs. Every request and every redirect must go to an allowed GitHub host
    /// over https; a file is streamed to "&lt;name&gt;.part", checked (size, then SHA-256 when known), cleaned if it
    /// is a config, and only then renamed into place, so the folder watchers never list a half-written or unchecked
    /// file. Nothing here throws: every problem comes back as a result with a message.
    /// </summary>
    internal sealed class CommunityDownloader : IDisposable
    {
        private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(45);
        public static readonly TimeSpan CatalogCacheAge = TimeSpan.FromMinutes(30);
        private const int MaxRedirects = 5;

        private readonly HttpClient client;
        // How long one read of a response body may wait for data before the transfer counts as stopped
        private readonly TimeSpan stallTimeout;

        /// <param name="handler">For tests; it must not follow redirects itself.</param>
        /// <param name="stallTimeout">For tests; 30 seconds when not given.</param>
        public CommunityDownloader(HttpMessageHandler? handler = null, TimeSpan? stallTimeout = null)
        {
            this.stallTimeout = stallTimeout ?? TimeSpan.FromSeconds(30);
            // Redirects are followed by hand so each hop's host is checked
            client = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Whales2");
        }

        public void Dispose() => client.Dispose();

        public async Task<CommunityDownloadResult> DownloadAsync(CommunityDownload request, IProgress<double>? progress, CancellationToken token)
        {
            string name = request.FileName;
            string? part = null;
            try
            {
                if (!CommunityCatalog.IsFileFor(name, request.Kind))
                    return Failed($"\"{name}\" isn't a {CommunityCatalog.ExtensionFor(request.Kind)} file name Whales will save.");
                long max = CommunityCatalog.MaxBytes(request.Kind);
                if (request.Size is long announcedSize && (announcedSize <= 0 || announcedSize > max))
                    return Failed($"{name} is {FormatSize(announcedSize)}, more than Whales downloads for a {KindName(request.Kind)}.");
                if (request.Sha256 != null && !CommunityCatalog.IsSha256(request.Sha256))
                    return Failed($"The checksum listed for {name} isn't a SHA-256.");
                if (request.Kind == CatalogKind.Config && request.ConfigRules == null)
                    return Failed("Whales can't check this config right now.");
                if (!CommunityCatalog.IsAllowedUrl(request.Url))
                    return Failed($"{name} isn't on GitHub, so Whales won't download it.");

                string folder = Path.GetFullPath(request.Folder);
                string target = Path.GetFullPath(Path.Combine(folder, name));
                if (!string.Equals(Path.GetDirectoryName(target), Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase))
                    return Failed($"\"{name}\" isn't a file name Whales will save.");
                if (File.Exists(target))
                {
                    if (!request.SaveUnderFreeName) return new CommunityDownloadResult(DownloadStatus.AlreadyThere, $"You already have {name}.", target);
                    string? free = FreeName(folder, name);
                    if (free == null) return Failed($"Whales couldn't find a free name to save {name} under. Remove old copies of it and try again.");
                    target = Path.Combine(folder, free);
                }

                Directory.CreateDirectory(folder);
                part = target + ".part";

                using var response = await GetAsync(request.Url, token);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    return Failed($"{name} isn't on GitHub anymore.");
                if (!response.IsSuccessStatusCode)
                    return Failed($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase} for {name}.");

                long? length = response.Content.Headers.ContentLength;
                if (length > max)
                    return Failed($"{name} is {FormatSize(length.Value)}, more than Whales downloads for a {KindName(request.Kind)}.");
                if (request.Size is long expectedLength && length is long sent && sent != expectedLength)
                    return Failed($"GitHub is sending {sent:N0} bytes for {name}, but the list says {expectedLength:N0}.");

                long total = request.Size ?? length ?? 0;
                long done = 0;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var stream = await response.Content.ReadAsStreamAsync(token))
                await using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                {
                    var buffer = new byte[1 << 16];
                    var clock = Stopwatch.StartNew();
                    long lastReport = -1;
                    while (true)
                    {
                        int read;
                        using (var stall = CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            stall.CancelAfter(stallTimeout);
                            try
                            {
                                read = await stream.ReadAsync(buffer, stall.Token);
                            }
                            catch (OperationCanceledException) when (!token.IsCancellationRequested)
                            {
                                return Failed($"The download of {name} stopped for {stallTimeout.TotalSeconds:0} seconds.");
                            }
                            // A connection reset or a body that ends early (HttpIOException is an IOException too)
                            catch (IOException) when (!token.IsCancellationRequested)
                            {
                                return Failed($"The download of {name} was cut off. Check your internet connection and try again.");
                            }
                        }
                        if (read == 0) break;

                        done += read;
                        if (done > max || (request.Size is long limit && done > limit))
                            return Failed($"{name} is bigger than it should be, so it wasn't saved.");
                        hash.AppendData(buffer, 0, read);
                        await file.WriteAsync(buffer.AsMemory(0, read), token);

                        long now = clock.ElapsedMilliseconds;
                        if (progress != null && total > 0 && now - lastReport >= 100)
                        {
                            lastReport = now;
                            progress.Report(Math.Min(1.0, (double)done / total));
                        }
                    }
                }

                if (done == 0) return Failed($"GitHub sent an empty file for {name}.");
                if (request.Size is long size && done != size)
                    return Failed($"The download of {name} is {done:N0} bytes, but the list says {size:N0}.");
                progress?.Report(1.0);

                string actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                if (request.Sha256 != null && actual != request.Sha256.ToLowerInvariant())
                    return Failed($"{name} doesn't match its SHA-256 checksum, so it wasn't saved. Try again later.");

                string message = request.Sha256 != null ? "SHA-256 matches" : "Size matches";
                if (request.Kind == CatalogKind.Config)
                {
                    string text = await File.ReadAllTextAsync(part, token);
                    var import = CommunityConfigImport.Sanitize(text, request.ConfigRules!);
                    if (import.Error != null) return Failed($"{name}: {import.Error}");
                    await File.WriteAllTextAsync(part, import.Json, new UTF8Encoding(false), token);
                }

                File.Move(part, target);
                part = null;
                return new CommunityDownloadResult(DownloadStatus.Done, message, target);
            }
            // Stopping can also surface as an IOException from the aborted connection
            catch (Exception) when (token.IsCancellationRequested)
            {
                return new CommunityDownloadResult(DownloadStatus.Cancelled, $"Stopped the download of {name}.");
            }
            catch (Exception ex)
            {
                return Failed(Friendly(ex, name));
            }
            finally
            {
                if (part != null) TryDelete(part);
            }

            static CommunityDownloadResult Failed(string message) => new(DownloadStatus.Failed, message);
        }

        /// <summary>
        /// The catalog: the saved copy at <paramref name="cachePath"/> while it is younger than
        /// <see cref="CatalogCacheAge"/> (unless <paramref name="refresh"/>), otherwise from GitHub, falling back to an
        /// older saved copy when GitHub can't be reached.
        /// </summary>
        public async Task<CatalogLoad> LoadCatalogAsync(Uri url, string cachePath, bool refresh, string appVersion, CancellationToken token)
        {
            DateTime? savedUtc = null;
            try
            {
                if (File.Exists(cachePath)) savedUtc = File.GetLastWriteTimeUtc(cachePath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            if (!refresh && savedUtc is DateTime saved && DateTime.UtcNow - saved < CatalogCacheAge && saved <= DateTime.UtcNow.AddMinutes(5))
            {
                var cached = ReadCache(cachePath, appVersion);
                if (cached is { Error: null }) return new CatalogLoad(cached, CatalogSource.Cache, saved, false, null);
            }

            try
            {
                if (!CommunityCatalog.IsAllowedUrl(url)) throw new InvalidOperationException("The community list address isn't on GitHub.");
                using var response = await GetAsync(url, token);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    // The list was taken down (or never published): an old copy would show files that are gone
                    TryDelete(cachePath);
                    return new CatalogLoad(null, CatalogSource.Network, null, true, null);
                }
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}.", null, response.StatusCode);

                string text = await ReadTextAsync(response, CommunityCatalog.MaxCatalogBytes, token);
                var result = CommunityCatalog.Parse(text, appVersion);
                if (result.Error == null) WriteCache(cachePath, text);
                return new CatalogLoad(result, CatalogSource.Network, DateTime.UtcNow, false, null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new CatalogLoad(null, CatalogSource.Network, null, false, "Stopped.");
            }
            catch (Exception ex)
            {
                string error = Friendly(ex, "the community list");
                var stale = savedUtc != null ? ReadCache(cachePath, appVersion) : null;
                if (stale is { Error: null }) return new CatalogLoad(stale, CatalogSource.StaleCache, savedUtc, false, error);
                return new CatalogLoad(null, CatalogSource.Network, null, false, error);
            }
        }

        /// <summary>GET that follows up to <see cref="MaxRedirects"/> redirects, each to an allowed host.</summary>
        private async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken token)
        {
            for (int hop = 0; ; hop++)
            {
                if (!CommunityCatalog.IsAllowedUrl(url))
                    throw new InvalidOperationException($"GitHub sent the download to {url.Host}, which Whales doesn't download from.");

                HttpResponseMessage response;
                using (var headers = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    headers.CancelAfter(HeaderTimeout);
                    try
                    {
                        response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, headers.Token);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        throw new TimeoutException($"GitHub didn't answer within {HeaderTimeout.TotalSeconds:0} seconds.");
                    }
                }

                int status = (int)response.StatusCode;
                if (status is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    response.Dispose();
                    if (hop >= MaxRedirects) throw new InvalidOperationException("GitHub redirected the download too many times.");
                    url = location.IsAbsoluteUri ? location : new Uri(url, location);
                    continue;
                }
                return response;
            }
        }

        private async Task<string> ReadTextAsync(HttpResponseMessage response, int maxBytes, CancellationToken token)
        {
            if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidDataException("The community list is too big to be real.");
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var memory = new MemoryStream();
            var buffer = new byte[1 << 14];
            while (true)
            {
                int read;
                // Like the file downloads: a connection that stops sending after the headers must not hang the Community tab
                using (var stall = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    stall.CancelAfter(stallTimeout);
                    try
                    {
                        read = await stream.ReadAsync(buffer, stall.Token);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        throw new TimeoutException($"GitHub stopped sending the community list for {stallTimeout.TotalSeconds:0} seconds.");
                    }
                    catch (IOException ex) when (!token.IsCancellationRequested)
                    {
                        // No status code: Friendly says to check the internet connection
                        throw new HttpRequestException("The community list download was cut off.", ex);
                    }
                }
                if (read == 0) break;
                if (memory.Length + read > maxBytes) throw new InvalidDataException("The community list is too big to be real.");
                memory.Write(buffer, 0, read);
            }
            // UTF-8, with or without a byte order mark
            return new UTF8Encoding(false).GetString(memory.GetBuffer(), 0, (int)memory.Length).TrimStart('﻿');
        }

        private static CatalogParseResult? ReadCache(string path, string appVersion)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > CommunityCatalog.MaxCatalogBytes) return null;
                return CommunityCatalog.Parse(File.ReadAllText(path), appVersion);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static void WriteCache(string path, string text)
        {
            try
            {
                string? folder = Path.GetDirectoryName(Path.GetFullPath(path));
                if (folder != null) Directory.CreateDirectory(folder);
                string temp = path + ".tmp";
                File.WriteAllText(temp, text, new UTF8Encoding(false));
                File.Move(temp, path, overwrite: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static string Friendly(Exception ex, string what) => ex switch
        {
            TimeoutException or InvalidOperationException or InvalidDataException => ex.Message,
            HttpRequestException { StatusCode: null } => $"Couldn't reach GitHub for {what}. Check your internet connection.",
            HttpRequestException => ex.Message,
            UnauthorizedAccessException => $"Windows didn't let Whales save {what}. Is the folder read-only?",
            IOException => $"Couldn't save {what}: {ex.Message}",
            _ => $"Couldn't get {what}: {ex.Message}",
        };

        private static string KindName(CatalogKind kind) => kind == CatalogKind.Model ? "model" : "config";

        /// <summary>
        /// A name in <paramref name="folder"/> that is free for a second file called <paramref name="fileName"/>:
        /// "&lt;name&gt; (community).ext", then "(community 2)" up to 99. The name is shortened to fit when needed.
        /// Null when none is free.
        /// </summary>
        internal static string? FreeName(string folder, string fileName)
        {
            string extension = Path.GetExtension(fileName);
            string stem = Path.GetFileNameWithoutExtension(fileName);
            for (int i = 1; i <= 99; i++)
            {
                string suffix = i == 1 ? " (community)" : $" (community {i})";
                int room = CommunityCatalog.MaxFileNameLength - suffix.Length - extension.Length;
                if (room <= 0) return null;
                string start = stem.Length > room ? stem[..room] : stem;
                if (start.Length > 0 && char.IsHighSurrogate(start[^1])) start = start[..^1];
                string candidate = start.TrimEnd(' ', '.') + suffix + extension;
                if (!CommunityCatalog.IsSafeFileName(candidate)) continue;
                string path = Path.Combine(folder, candidate);
                if (!File.Exists(path) && !File.Exists(path + ".part")) return candidate;
            }
            return null;
        }

        /// <summary>"12.3 MB", "640 KB", "512 bytes".</summary>
        public static string FormatSize(long bytes)
        {
            if (bytes >= 10L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0} MB";
            if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.0} MB";
            if (bytes >= 1024) return $"{bytes / 1024.0:0} KB";
            return $"{bytes} bytes";
        }
    }

    /// <summary>
    /// Which community entries are in the library, and under which file name. A downloaded config is rewritten when
    /// it is cleaned, so its bytes never match the catalog's SHA-256, and a file may be saved under another name when
    /// a different file already has the entry's name; so the Community tab remembers its own downloads here
    /// (bin\cache\community-downloads.json). Used from the UI thread only.
    /// </summary>
    internal sealed class CommunityLibrary
    {
        private const int MaxRecords = 5000;
        private const int MaxFileBytes = 2 * 1024 * 1024;

        private readonly string path;
        private readonly Dictionary<string, (string File, string Sha256)> records = new(StringComparer.Ordinal);

        private CommunityLibrary(string path) => this.path = path;

        /// <summary>The saved list at <paramref name="path"/>; empty when it is missing or can't be read.</summary>
        public static CommunityLibrary Load(string path)
        {
            var library = new CommunityLibrary(path);
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > MaxFileBytes) return library;
                using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { MaxDepth = 4 });
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return library;
                foreach (var property in doc.RootElement.EnumerateObject())
                {
                    if (library.records.Count >= MaxRecords) break;
                    if (property.Value.ValueKind != JsonValueKind.Object) continue;
                    string? file = property.Value.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
                    string? sha = property.Value.TryGetProperty("sha256", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                    if (CommunityCatalog.IsSafeFileName(file) && CommunityCatalog.IsSha256(sha))
                        library.records[property.Name] = (file!, sha!.ToLowerInvariant());
                }
            }
            catch (JsonException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return library;
        }

        /// <summary>
        /// The name of the file in <paramref name="folder"/> that holds <paramref name="entry"/>, when this list says it
        /// was downloaded with the same SHA-256 and the file is still there; otherwise null.
        /// </summary>
        public string? SavedFile(CatalogEntry entry, string folder)
        {
            if (!records.TryGetValue(Key(entry), out var record) || record.Sha256 != entry.Sha256) return null;
            if (!CommunityCatalog.IsFileFor(record.File, entry.Kind)) return null;
            return File.Exists(Path.Combine(folder, record.File)) ? record.File : null;
        }

        public void Remember(CatalogEntry entry, string fileName)
        {
            if (!CommunityCatalog.IsFileFor(fileName, entry.Kind)) return;
            records.Remove(Key(entry));
            while (records.Count >= MaxRecords) records.Remove(records.Keys.First());
            records[Key(entry)] = (fileName, entry.Sha256);
            Save();
        }

        /// <summary>
        /// True when the file at <paramref name="filePath"/> is <paramref name="size"/> bytes with the SHA-256
        /// <paramref name="sha256"/>. The size is checked first, so a different file is rarely read.
        /// </summary>
        public static bool HasSameBytes(string filePath, long size, string sha256)
        {
            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists || info.Length != size) return false;
                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
                string actual = Convert.ToHexString(SHA256.HashData(stream));
                return string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static string Key(CatalogEntry entry) => (entry.Kind == CatalogKind.Model ? "model/" : "config/") + entry.Id;

        private void Save()
        {
            try
            {
                string? folder = Path.GetDirectoryName(Path.GetFullPath(path));
                if (folder != null) Directory.CreateDirectory(folder);
                var json = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
                foreach (var (key, record) in records)
                    json[key] = new Dictionary<string, string> { ["file"] = record.File, ["sha256"] = record.Sha256 };
                string temp = path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(json, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                File.Move(temp, path, overwrite: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
