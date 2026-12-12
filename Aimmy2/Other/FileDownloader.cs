using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;

namespace Whales2.Other
{
    /// <summary>
    /// A file to fetch into <see cref="Folder"/> (bin\models or bin\configs). <see cref="Size"/> is checked when given;
    /// configs are cleaned with <see cref="ConfigRules"/>. When <see cref="FileName"/> is taken, the result is
    /// <see cref="DownloadStatus.AlreadyThere"/>.
    /// </summary>
    internal sealed record FileDownload(
        Uri Url,
        string FileName,
        DownloadKind Kind,
        string Folder,
        long? Size,
        ConfigImportRules? ConfigRules);

    internal enum DownloadStatus { Done, AlreadyThere, Failed, Cancelled }

    internal sealed record FileDownloadResult(DownloadStatus Status, string Message, string? Path = null);

    /// <summary>
    /// Downloads for the Aimmy tabs. Every request and every redirect must go to an allowed GitHub host over https; a
    /// file is streamed to "&lt;name&gt;.part", its size checked, cleaned if it is a config, and only then renamed into
    /// place, so the folder watchers never list a half-written or unchecked file. Nothing here throws: every problem
    /// comes back as a result with a message.
    /// </summary>
    internal sealed class FileDownloader : IDisposable
    {
        private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(45);
        private const int MaxRedirects = 5;

        private readonly HttpClient client;
        // How long one read of a response body may wait for data before the transfer counts as stopped
        private readonly TimeSpan stallTimeout;

        /// <param name="handler">For tests; it must not follow redirects itself.</param>
        /// <param name="stallTimeout">For tests; 30 seconds when not given.</param>
        public FileDownloader(HttpMessageHandler? handler = null, TimeSpan? stallTimeout = null)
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

        public async Task<FileDownloadResult> DownloadAsync(FileDownload request, IProgress<double>? progress, CancellationToken token)
        {
            string name = request.FileName;
            string? part = null;
            try
            {
                if (!DownloadRules.IsFileFor(name, request.Kind))
                    return Failed($"\"{name}\" isn't a {DownloadRules.ExtensionFor(request.Kind)} file name Whales will save.");
                long max = DownloadRules.MaxBytes(request.Kind);
                if (request.Size is long announcedSize && (announcedSize <= 0 || announcedSize > max))
                    return Failed($"{name} is {FormatSize(announcedSize)}, more than Whales downloads for a {KindName(request.Kind)}.");
                if (request.Kind == DownloadKind.Config && request.ConfigRules == null)
                    return Failed("Whales can't check this config right now.");
                if (!DownloadRules.IsAllowedUrl(request.Url))
                    return Failed($"{name} isn't on GitHub, so Whales won't download it.");

                string folder = Path.GetFullPath(request.Folder);
                string target = Path.GetFullPath(Path.Combine(folder, name));
                if (!string.Equals(Path.GetDirectoryName(target), Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase))
                    return Failed($"\"{name}\" isn't a file name Whales will save.");
                if (File.Exists(target))
                    return new FileDownloadResult(DownloadStatus.AlreadyThere, $"You already have {name}.", target);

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
                    return Failed($"GitHub is sending {sent:N0} bytes for {name}, but its file list says {expectedLength:N0}.");

                long total = request.Size ?? length ?? 0;
                long done = 0;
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
                    return Failed($"The download of {name} is {done:N0} bytes, but GitHub's file list says {size:N0}.");
                progress?.Report(1.0);

                if (request.Kind == DownloadKind.Config)
                {
                    string text = await File.ReadAllTextAsync(part, token);
                    var import = ConfigImport.Sanitize(text, request.ConfigRules!);
                    if (import.Error != null) return Failed($"{name}: {import.Error}");
                    await File.WriteAllTextAsync(part, import.Json, new UTF8Encoding(false), token);
                }

                File.Move(part, target);
                part = null;
                return new FileDownloadResult(DownloadStatus.Done, "Size matches", target);
            }
            // Stopping can also surface as an IOException from the aborted connection
            catch (Exception) when (token.IsCancellationRequested)
            {
                return new FileDownloadResult(DownloadStatus.Cancelled, $"Stopped the download of {name}.");
            }
            catch (Exception ex)
            {
                return Failed(Friendly(ex, name));
            }
            finally
            {
                if (part != null) TryDelete(part);
            }

            static FileDownloadResult Failed(string message) => new(DownloadStatus.Failed, message);
        }

        /// <summary>GET that follows up to <see cref="MaxRedirects"/> redirects, each to an allowed host.</summary>
        private async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken token)
        {
            for (int hop = 0; ; hop++)
            {
                if (!DownloadRules.IsAllowedUrl(url))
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

        private static string KindName(DownloadKind kind) => kind == DownloadKind.Model ? "model" : "config";

        /// <summary>"12.3 MB", "640 KB", "512 bytes".</summary>
        public static string FormatSize(long bytes)
        {
            if (bytes >= 10L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0} MB";
            if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.0} MB";
            if (bytes >= 1024) return $"{bytes / 1024.0:0} KB";
            return $"{bytes} bytes";
        }
    }
}
