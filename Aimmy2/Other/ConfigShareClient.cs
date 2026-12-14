using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace Whales2.Other
{
    /// <summary>A code made for an uploaded config ("ABCD-EFGH"), or why there isn't one.</summary>
    internal sealed record ShareUploadResult(string? Code, string? Error);

    /// <summary>The config a code points to (its name and settings JSON, not cleaned yet), or why it couldn't be had.</summary>
    internal sealed record ShareDownloadResult(string? Name, string? SettingsJson, string? Error);

    /// <summary>
    /// Whales' config storage (website/config-share, a Cloudflare Worker with a D1 database): uploading a config gives a
    /// short code; anyone's Whales gets the config back with that code. Only a config's settings and name are sent,
    /// already cleaned by <see cref="ConfigImport"/> (no device, board, port, capture or display settings).
    /// </summary>
    internal static class ConfigShareClient
    {
        public const string DefaultBaseUrl = "https://whales.raggy.cc/api/configs";
        /// <summary>For testing against a local `wrangler dev`: an http(s) address here replaces <see cref="DefaultBaseUrl"/>.</summary>
        public const string BaseUrlVariable = "WHALES_CONFIG_SHARE_URL";

        private const int MaxResponseBytes = 64 * 1024;
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

        // 8 characters without 0 1 I L O U, as "ABCD-EFGH"; also found inside other text such as a pasted link
        private const string CodeChars = "[2-9A-HJKMNP-TV-Z]";
        private static readonly Regex CodePattern = new($@"(?<![A-Za-z0-9])({CodeChars}{{4}})[ -]?({CodeChars}{{4}})(?![A-Za-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // The storage never redirects: not following redirects keeps every request on its address
        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Whales2");
            return client;
        }

        public static Uri BaseUrl
        {
            get
            {
                string? custom = Environment.GetEnvironmentVariable(BaseUrlVariable);
                if (!string.IsNullOrWhiteSpace(custom) && Uri.TryCreate(custom.Trim().TrimEnd('/'), UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                    return uri;
                return new Uri(DefaultBaseUrl);
            }
        }

        /// <summary>
        /// The code in the text as "ABCD-EFGH" (upper case), or null. Accepts "abcd efgh", "ABCDEFGH" and links. A code
        /// written with its dash wins over one without, so two ordinary 4-letter words before it aren't taken for it.
        /// </summary>
        public static string? FindCode(string? text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 2000) return null;
            Match? first = null;
            for (var match = CodePattern.Match(text); match.Success; match = match.NextMatch())
            {
                if (match.Value.Contains('-')) return Format(match);
                first ??= match;
            }
            return first == null ? null : Format(first);

            static string Format(Match m) => $"{m.Groups[1].Value}-{m.Groups[2].Value}".ToUpperInvariant();
        }

        /// <summary>A code in text from elsewhere (the clipboard): only one with its dash, or text that is nothing but a code.</summary>
        public static string? FindCodeStrict(string? text)
        {
            string? code = FindCode(text);
            if (code == null) return null;
            string trimmed = text!.Trim();
            bool alone = Regex.IsMatch(trimmed, $@"^{CodeChars}{{4}}[ -]?{CodeChars}{{4}}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return alone || trimmed.Contains(code, StringComparison.OrdinalIgnoreCase) ? code : null;
        }

        /// <summary>Uploads a config (its name and cleaned settings JSON) and returns its code.</summary>
        public static async Task<ShareUploadResult> UploadAsync(string name, string settingsJson, CancellationToken token)
        {
            var body = new JObject { ["name"] = name, ["settings"] = JObject.Parse(settingsJson) };
            using var content = new StringContent(body.ToString(Formatting.None), new UTF8Encoding(false), "application/json");
            var (status, json, error) = await SendAsync(new HttpRequestMessage(HttpMethod.Post, BaseUrl) { Content = content }, token);
            if (error != null) return new(null, error);
            if (status == HttpStatusCode.Created && FindCode(Text(json, "code")) is { } code) return new(code, null);
            return new(null, ServerError(status, json, "Whales' config storage didn't make a code."));
        }

        /// <summary>Gets the config for a code ("ABCD-EFGH").</summary>
        public static async Task<ShareDownloadResult> DownloadAsync(string code, CancellationToken token)
        {
            var url = new Uri(BaseUrl.AbsoluteUri.TrimEnd('/') + "/" + Uri.EscapeDataString(code));
            var (status, json, error) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, url), token);
            if (error != null) return new(null, null, error);
            if (status == HttpStatusCode.OK && json?["settings"] is JObject settings)
                return new(Text(json, "name") ?? "", settings.ToString(Formatting.None), null);
            // Only the storage's own answer means "no such code": another 404 (the site behind it) is a storage problem
            if (status == HttpStatusCode.NotFound && Text(json, "error") != null)
                return new(null, null, "No config has that code. Check it and try again.");
            return new(null, null, ServerError(status, json, "Whales' config storage didn't send the config."));
        }

        /// <summary>The status and JSON body (at most <see cref="MaxResponseBytes"/>), or a plain error when there was no answer.</summary>
        private static async Task<(HttpStatusCode Status, JObject? Json, string? Error)> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using (request)
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(RequestTimeout);
                try
                {
                    using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                    var buffer = new MemoryStream();
                    var chunk = new byte[8192];
                    int read;
                    while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
                    {
                        if (buffer.Length + read > MaxResponseBytes)
                            return (response.StatusCode, null, "Whales' config storage sent more than a config.");
                        buffer.Write(chunk, 0, read);
                    }
                    return (response.StatusCode, ParseObject(buffer.ToArray()), null);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    return (0, null, $"Whales' config storage didn't answer within {RequestTimeout.TotalSeconds:0} seconds. Try again.");
                }
                catch (HttpRequestException ex)
                {
                    return (0, null, $"Couldn't reach Whales' config storage. Check your internet connection. ({ex.Message})");
                }
                catch (IOException ex)
                {
                    return (0, null, $"The connection to Whales' config storage broke off. Try again. ({ex.Message})");
                }
            }
        }

        /// <summary>A text field of the answer, or null when it's missing or not text.</summary>
        private static string? Text(JObject? json, string key) =>
            json?[key] is JValue { Type: JTokenType.String } value ? (string?)value.Value : null;

        private static JObject? ParseObject(byte[] bytes)
        {
            if (bytes.Length == 0) return null;
            try
            {
                using var reader = new JsonTextReader(new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false)))
                {
                    DateParseHandling = DateParseHandling.None,
                    FloatParseHandling = FloatParseHandling.Double,
                    MaxDepth = 16,
                };
                return JToken.ReadFrom(reader) as JObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>The storage's own message (one line, cut to length), else <paramref name="fallback"/> with the status.</summary>
        private static string ServerError(HttpStatusCode status, JObject? json, string fallback)
        {
            string message = DownloadRules.Clean(Text(json, "error"), 200);
            if (message.Length > 0) return message;
            // Cloudflare's own rate limit in front of the storage answers 429 with plain text ("error code: 1015")
            if (status == HttpStatusCode.TooManyRequests)
                return "Too many requests from your connection. Wait a few seconds and try again.";
            return status == 0 ? fallback : $"{fallback} (HTTP {(int)status})";
        }
    }
}
