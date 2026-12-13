using System.IO;
using System.Net.Http;

namespace Whales2.Other
{
    /// <summary>
    /// The HTTP part of Whales' GitHub downloads (the Aimmy tabs and the TensorRT setup): the request and every redirect
    /// must go to an allowed GitHub host over https (checked before each hop is requested), the headers must come within
    /// <see cref="HeaderTimeout"/>, and a read of the body that gets no data for <see cref="StallTimeout"/> counts as stopped.
    /// </summary>
    internal sealed class GitHubDownloadClient : IDisposable
    {
        public static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(45);
        public const int MaxRedirects = 5;

        private readonly HttpClient client;

        /// <param name="handler">For tests; it must not follow redirects itself.</param>
        /// <param name="stallTimeout">For tests; 30 seconds when not given.</param>
        public GitHubDownloadClient(HttpMessageHandler? handler = null, TimeSpan? stallTimeout = null)
        {
            StallTimeout = stallTimeout ?? TimeSpan.FromSeconds(30);
            // Redirects are followed by hand so each hop's host is checked
            client = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Whales2");
        }

        /// <summary>How long one read of a response body may wait for data.</summary>
        public TimeSpan StallTimeout { get; }

        public void Dispose() => client.Dispose();

        /// <summary>
        /// GET (headers only) that follows up to <see cref="MaxRedirects"/> redirects, each to an allowed host. Throws
        /// <see cref="InvalidOperationException"/> for a host Whales doesn't download from and <see cref="TimeoutException"/>
        /// when GitHub doesn't answer.
        /// </summary>
        public async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken token)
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

        /// <summary>One read of a response body. Throws <see cref="TimeoutException"/> when no data came for <see cref="StallTimeout"/>.</summary>
        public async Task<int> ReadAsync(Stream body, Memory<byte> buffer, CancellationToken token)
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
            stall.CancelAfter(StallTimeout);
            try
            {
                return await body.ReadAsync(buffer, stall.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException($"No data came for {StallTimeout.TotalSeconds:0} seconds.");
            }
        }
    }
}
