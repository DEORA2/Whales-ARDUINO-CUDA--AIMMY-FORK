using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Whales2.Other.PhoneRemote
{
    /// <summary>The answer to a phone's command: whether it worked and a short line for the phone to show.</summary>
    internal readonly record struct RemoteReply(bool Ok, string Message);

    /// <summary>
    /// The phone remote's web server: a page and a small JSON API on the home network. Plain HTTP/1.1 on a TcpListener,
    /// because HttpListener needs an admin URL reservation for anything but localhost.
    /// <para>Only private network addresses (and this PC) may connect. Every API call except pairing carries the
    /// pairing secret as a bearer token; pairing by PIN only works while the pairing card was opened recently, and is
    /// rate limited. Requests must name this PC in Host (no DNS rebinding), and POSTs must be JSON from this page's own
    /// origin (no cross-site forms or no-cors fetches). Requests run on thread-pool threads: the
    /// status comes from <see cref="StatusJson"/> (a snapshot the UI thread publishes) and commands go to
    /// <see cref="HandleCommand"/>, which marshals to the UI thread itself.</para>
    /// </summary>
    internal sealed class PhoneRemoteServer
    {
        private const int MaxConnections = 16;
        private const int MaxConnectionsPerAddress = 4;
        private const int MaxHeaderBytes = 8 * 1024;
        private const int MaxBodyBytes = 4 * 1024;
        private const int MaxRequestsPerConnection = 1000;
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

        // PIN guesses: a few a minute, and PhoneRemoteSettings.PinTriesTotal per PIN (kept across restarts)
        private const int PinTriesPerMinute = 5;
        private readonly object _pinGate = new();
        private readonly Queue<DateTime> _recentPinFailures = new();
        private string _pinForRecent = "";

        private readonly ConcurrentDictionary<TcpClient, IPAddress> _clients = new();
        private readonly ConcurrentDictionary<IPAddress, int> _perAddress = new();
        private readonly ConcurrentDictionary<IPAddress, DateTime> _phonesSeen = new();
        private TcpListener? _listener;
        private CancellationTokenSource? _cts;

        /// <summary>The latest status as JSON. Called on server threads, so it must only read a published snapshot.</summary>
        public Func<string>? StatusJson { get; set; }

        /// <summary>Runs a phone's command (already parsed and size-checked). Called on server threads.</summary>
        public Func<JsonElement, CancellationToken, Task<RemoteReply>>? HandleCommand { get; set; }

        /// <summary>Called on a server thread when a phone asks for the status (for example to keep GPU readings fresh).</summary>
        public Action? StatusRequested { get; set; }

        public int Port { get; private set; }
        public bool IsRunning => _listener != null;

        /// <summary>Phones that sent an authorised request in the last 10 seconds.</summary>
        public int PhonesConnected
        {
            get
            {
                var since = DateTime.UtcNow - TimeSpan.FromSeconds(10);
                return _phonesSeen.Count(p => p.Value >= since);
            }
        }

        /// <summary>Listens on <paramref name="preferredPort"/> or one of the next 9 ports. False with a reason when none is free.</summary>
        public bool Start(int preferredPort, out string? error)
        {
            error = null;
            if (_listener != null) return true;

            // Tests set WHALES_PHONE_REMOTE_BIND=127.0.0.1 to stay off the network (and away from the firewall prompt)
            var bind = IPAddress.TryParse(Environment.GetEnvironmentVariable("WHALES_PHONE_REMOTE_BIND"), out var testBind)
                ? testBind : IPAddress.Any;

            SocketException? last = null;
            for (int port = preferredPort; port < preferredPort + 10 && port <= 65535; port++)
            {
                var listener = new TcpListener(bind, port);
                listener.Server.ExclusiveAddressUse = true;
                try
                {
                    listener.Start(32);
                }
                catch (SocketException ex)
                {
                    last = ex;
                    listener.Stop();
                    continue;
                }

                _listener = listener;
                _cts = new CancellationTokenSource();
                Port = port;
                _ = AcceptLoopAsync(listener, _cts.Token);
                return true;
            }

            error = $"No free network port between {preferredPort} and {preferredPort + 9} ({last?.SocketErrorCode})";
            return false;
        }

        /// <summary>Stops listening and drops every connection. Safe to call from the UI thread: it never waits for requests.</summary>
        public void Stop()
        {
            var listener = Interlocked.Exchange(ref _listener, null);
            if (listener == null) return;

            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
            try { listener.Stop(); } catch (SocketException) { }
            foreach (var client in _clients.Keys)
            {
                try { client.Client.Close(0); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
            }
            _clients.Clear();
            _perAddress.Clear();
            _phonesSeen.Clear();
        }

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException)
                {
                    if (ct.IsCancellationRequested) return;
                    continue;
                }

                var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (remote != null && remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
                // One device can't take every slot (a phone needs one or two)
                bool admitted = remote != null && IsLocalNetwork(remote) && _clients.Count < MaxConnections
                                && _perAddress.AddOrUpdate(remote, 1, (_, n) => n + 1) <= MaxConnectionsPerAddress;
                if (!admitted)
                {
                    if (remote != null && IsLocalNetwork(remote)) ReleaseAddress(remote);
                    try { client.Client.Close(0); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
                    client.Dispose();
                    continue;
                }

                _clients[client] = remote!;
                _ = ServeConnectionAsync(client, remote!, ct);
            }
        }

        private void ReleaseAddress(IPAddress address)
        {
            while (_perAddress.TryGetValue(address, out int n))
            {
                if (n <= 1 ? _perAddress.TryRemove(new KeyValuePair<IPAddress, int>(address, n))
                           : _perAddress.TryUpdate(address, n - 1, n))
                    return;
            }
        }

        /// <summary>This PC, private IPv4 ranges (10/8, 172.16/12, 192.168/16), link-local, 100.64/10 (Tailscale and
        /// similar VPNs) and IPv6 link-local / unique-local. Anything else (a forwarded port) is refused.</summary>
        internal static bool IsLocalNetwork(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address)) return true;
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = address.GetAddressBytes();
                return b[0] == 10
                    || (b[0] == 172 && (b[1] & 0xF0) == 16)
                    || (b[0] == 192 && b[1] == 168)
                    || (b[0] == 169 && b[1] == 254)
                    || (b[0] == 100 && (b[1] & 0xC0) == 64);
            }
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                byte[] b = address.GetAddressBytes();
                return address.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC;
            }
            return false;
        }

        private async Task ServeConnectionAsync(TcpClient client, IPAddress remote, CancellationToken ct)
        {
            try
            {
                client.NoDelay = true;
                using var stream = client.GetStream();
                var buffer = new byte[MaxHeaderBytes + MaxBodyBytes];
                int buffered = 0;

                for (int served = 0; served < MaxRequestsPerConnection && !ct.IsCancellationRequested; served++)
                {
                    // The first byte of the next request may take up to the idle timeout; the rest of it must be quick
                    using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    requestCts.CancelAfter(buffered > 0 ? RequestTimeout : IdleTimeout);

                    var request = await ReadRequestAsync(stream, buffer, buffered, requestCts, ct).ConfigureAwait(false);
                    if (request == null) return;
                    buffered = request.Leftover;

                    var response = await RouteAsync(request, remote, ct).ConfigureAwait(false);
                    bool keepAlive = request.KeepAlive && !request.Malformed && response.Status != 400 && served + 1 < MaxRequestsPerConnection;
                    await WriteResponseAsync(stream, response, keepAlive, request.Method == "HEAD", ct).ConfigureAwait(false);
                    if (!keepAlive) return;

                    if (buffered > 0)
                        Buffer.BlockCopy(buffer, request.LeftoverStart, buffer, 0, buffered);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // The phone went away or Whales is closing
            }
            finally
            {
                if (_clients.TryRemove(client, out _)) ReleaseAddress(remote);
                try { client.Client.Close(0); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
                client.Dispose();
            }
        }

        private sealed class Request
        {
            public string Method = "", Path = "";
            public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
            public byte[] Body = Array.Empty<byte>();
            public bool KeepAlive;
            public int Leftover, LeftoverStart;
            public bool Malformed;
        }

        /// <summary>Reads one request. Null when the phone closed the connection or went quiet.</summary>
        private static async Task<Request?> ReadRequestAsync(NetworkStream stream, byte[] buffer, int buffered,
            CancellationTokenSource requestCts, CancellationToken stop)
        {
            int headerEnd;
            bool started = buffered > 0;   // leftover bytes: the caller already started the request deadline
            while ((headerEnd = IndexOfHeaderEnd(buffer, buffered)) < 0)
            {
                if (buffered >= MaxHeaderBytes) return new Request { Malformed = true };
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer.AsMemory(buffered, MaxHeaderBytes - buffered), requestCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    return null;
                }
                if (read == 0) return null;
                buffered += read;
                // Once a request has started, all of it has to arrive within RequestTimeout (set once, never moved)
                if (!started)
                {
                    started = true;
                    requestCts.CancelAfter(RequestTimeout);
                }
            }

            var request = new Request();
            string head = Encoding.ASCII.GetString(buffer, 0, headerEnd);
            var lines = head.Split("\r\n");
            var parts = lines[0].Split(' ');
            if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
                return new Request { Malformed = true };
            request.Method = parts[0];
            request.Path = parts[1];
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) return new Request { Malformed = true };
                request.Headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }

            bool http11 = parts[2] == "HTTP/1.1";
            request.Headers.TryGetValue("Connection", out var connection);
            request.KeepAlive = http11
                ? !string.Equals(connection, "close", StringComparison.OrdinalIgnoreCase)
                : string.Equals(connection, "keep-alive", StringComparison.OrdinalIgnoreCase);

            if (request.Headers.ContainsKey("Transfer-Encoding"))
                return new Request { Malformed = true };

            int bodyStart = headerEnd + 4;
            int length = 0;
            if (request.Headers.TryGetValue("Content-Length", out var lengthText)
                && (!int.TryParse(lengthText, out length) || length < 0 || length > MaxBodyBytes))
                return new Request { Malformed = true };

            while (buffered - bodyStart < length)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer.AsMemory(buffered, buffer.Length - buffered), requestCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    return null;
                }
                if (read == 0) return null;
                buffered += read;
            }

            request.Body = buffer.AsSpan(bodyStart, length).ToArray();
            request.LeftoverStart = bodyStart + length;
            request.Leftover = buffered - request.LeftoverStart;
            return request;
        }

        private static int IndexOfHeaderEnd(byte[] buffer, int count)
        {
            for (int i = 3; i < count; i++)
                if (buffer[i] == '\n' && buffer[i - 1] == '\r' && buffer[i - 2] == '\n' && buffer[i - 3] == '\r')
                    return i - 3;
            return -1;
        }

        private readonly record struct Response(int Status, string ContentType, byte[] Body, string? Extra = null);

        private static Response Json(int status, object body) =>
            new(status, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(body));

        private static Response Error(int status, string message) => Json(status, new { ok = false, message });

        private async Task<Response> RouteAsync(Request request, IPAddress remote, CancellationToken ct)
        {
            if (request.Malformed) return Error(400, "Bad request");
            if (!HostIsThisPc(request)) return Error(400, "Open the remote with this PC's address");

            if (request.Method == "POST")
            {
                // Only this page's own requests: a cross-site form or no-cors fetch can't send JSON, and a browser
                // always tells where a page-made POST comes from
                if (!request.Headers.TryGetValue("Content-Type", out var type)
                    || !type.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                    return Error(415, "Send JSON");
                if (request.Headers.TryGetValue("Origin", out var origin)
                    && !string.Equals(origin, "http://" + request.Headers["Host"], StringComparison.OrdinalIgnoreCase))
                    return Error(403, "Not from the remote page");
            }

            string path = request.Path;
            int query = path.IndexOf('?');
            if (query >= 0) path = path[..query];

            switch (path)
            {
                case "/" or "/index.html":
                    return request.Method is "GET" or "HEAD" ? Asset("index.html", "text/html; charset=utf-8") : Error(405, "Method not allowed");
                case "/remote.css":
                    return request.Method is "GET" or "HEAD" ? Asset("remote.css", "text/css; charset=utf-8") : Error(405, "Method not allowed");
                case "/remote.js":
                    return request.Method is "GET" or "HEAD" ? Asset("remote.js", "text/javascript; charset=utf-8") : Error(405, "Method not allowed");
                case "/icon.svg":
                    return request.Method is "GET" or "HEAD" ? Asset("icon.svg", "image/svg+xml") : Error(405, "Method not allowed");
                case "/manifest.webmanifest":
                    return request.Method is "GET" or "HEAD" ? Asset("manifest.webmanifest", "application/manifest+json") : Error(405, "Method not allowed");

                case "/api/pair":
                    if (request.Method != "POST") return Error(405, "Method not allowed");
                    return Pair(request);

                case "/api/status":
                    if (request.Method != "GET") return Error(405, "Method not allowed");
                    if (!Authorised(request, remote)) return Error(401, "Not paired");
                    StatusRequested?.Invoke();
                    return new Response(200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(StatusJson?.Invoke() ?? "{}"));

                case "/api/command":
                    if (request.Method != "POST") return Error(405, "Method not allowed");
                    if (!Authorised(request, remote)) return Error(401, "Not paired");
                    return await CommandAsync(request, ct).ConfigureAwait(false);

                default:
                    return Error(404, "Not found");
            }
        }

        /// <summary>The Host header names this PC (an address of it, or localhost) on the remote's port. A DNS-rebinding
        /// page uses its own host name, so it's refused.</summary>
        private bool HostIsThisPc(Request request)
        {
            if (!request.Headers.TryGetValue("Host", out var host) || host.Length == 0) return false;
            string name = host;
            int port = 80;
            int colon = host.LastIndexOf(':');
            if (colon > 0 && host.IndexOf(']') < colon)
            {
                if (!int.TryParse(host[(colon + 1)..], out port)) return false;
                name = host[..colon];
            }
            if (port != Port) return false;
            name = name.Trim('[', ']');
            if (name.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
            return IPAddress.TryParse(name, out var address)
                   && (IPAddress.IsLoopback(address) || Volatile.Read(ref _allAddresses).Contains(address));
        }

        private bool Authorised(Request request, IPAddress remote)
        {
            if (!request.Headers.TryGetValue("Authorization", out var header)
                || !header.StartsWith("Bearer ", StringComparison.Ordinal))
                return false;

            byte[] given = Encoding.UTF8.GetBytes(header[7..].Trim());
            byte[] expected = Encoding.UTF8.GetBytes(PhoneRemoteSettings.Token);
            if (!CryptographicOperations.FixedTimeEquals(given, expected)) return false;

            _phonesSeen[remote] = DateTime.UtcNow;
            return true;
        }

        private Response Pair(Request request)
        {
            string? pin = null;
            try
            {
                using var doc = JsonDocument.Parse(request.Body, new JsonDocumentOptions { MaxDepth = 4 });
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("pin", out var value) && value.ValueKind == JsonValueKind.String)
                    pin = value.GetString();
            }
            catch (JsonException) { }
            if (pin == null) return Error(400, "Send the PIN");

            if (!PhoneRemoteSettings.PairingOpen)
                return Error(403, "In Whales, open Settings → Phone remote → Pair a phone first, then type the PIN it shows");

            string current = PhoneRemoteSettings.Pin;
            lock (_pinGate)
            {
                // A renewed PIN starts with a fresh budget (the total is kept by PhoneRemoteSettings)
                if (_pinForRecent != current)
                {
                    _pinForRecent = current;
                    _recentPinFailures.Clear();
                }

                if (PhoneRemoteSettings.PinFailures >= PhoneRemoteSettings.PinTriesTotal)
                    return Error(423, "Too many wrong PINs. In Whales, press New PIN under Settings → Phone remote, then try again");

                var now = DateTime.UtcNow;
                while (_recentPinFailures.Count > 0 && now - _recentPinFailures.Peek() > TimeSpan.FromMinutes(1))
                    _recentPinFailures.Dequeue();
                if (_recentPinFailures.Count >= PinTriesPerMinute)
                    return Error(429, "Too many tries. Wait a minute");

                bool ok = CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(pin.Trim()), Encoding.ASCII.GetBytes(current));
                if (!ok)
                {
                    PhoneRemoteSettings.RecordPinFailure();
                    _recentPinFailures.Enqueue(now);
                    int left = PhoneRemoteSettings.PinTriesTotal - PhoneRemoteSettings.PinFailures;
                    return Error(403, left > 0 ? $"Wrong PIN ({left} {(left == 1 ? "try" : "tries")} left)"
                                               : "Wrong PIN. In Whales, press New PIN under Settings → Phone remote, then try again");
                }
            }
            return Json(200, new { ok = true, token = PhoneRemoteSettings.Token });
        }

        private async Task<Response> CommandAsync(Request request, CancellationToken ct)
        {
            if (HandleCommand == null) return Error(503, "Whales isn't ready");
            try
            {
                using var doc = JsonDocument.Parse(request.Body, new JsonDocumentOptions { MaxDepth = 4 });
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return Error(400, "Bad command");
                var reply = await HandleCommand(doc.RootElement, ct).ConfigureAwait(false);
                return Json(reply.Ok ? 200 : 409, new { ok = reply.Ok, message = reply.Message });
            }
            catch (JsonException)
            {
                return Error(400, "Bad command");
            }
            catch (TimeoutException)
            {
                return Error(503, "Whales is busy. Try again");
            }
        }

        private static readonly ConcurrentDictionary<string, byte[]> AssetCache = new();

        private static Response Asset(string name, string contentType)
        {
            byte[]? body = AssetCache.GetOrAdd(name, static n =>
            {
                using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Whales.PhoneRemote." + n);
                if (stream == null) return Array.Empty<byte>();
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                return memory.ToArray();
            });
            return body.Length == 0 ? Error(404, "Not found") : new Response(200, contentType, body);
        }

        private static readonly Dictionary<int, string> Reasons = new()
        {
            [200] = "OK", [400] = "Bad Request", [401] = "Unauthorized", [403] = "Forbidden", [404] = "Not Found",
            [405] = "Method Not Allowed", [409] = "Conflict", [415] = "Unsupported Media Type", [423] = "Locked",
            [429] = "Too Many Requests", [503] = "Service Unavailable"
        };

        // The page only talks to this server: no inline code, no other origins, never framed
        private const string Csp = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; " +
                                   "connect-src 'self'; manifest-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

        private static async Task WriteResponseAsync(NetworkStream stream, Response response, bool keepAlive, bool headOnly, CancellationToken ct)
        {
            var head = new StringBuilder()
                .Append("HTTP/1.1 ").Append(response.Status).Append(' ').Append(Reasons.GetValueOrDefault(response.Status, "Error")).Append("\r\n")
                .Append("Content-Type: ").Append(response.ContentType).Append("\r\n")
                .Append("Content-Length: ").Append(response.Body.Length).Append("\r\n")
                .Append("Cache-Control: no-store\r\n")
                .Append("X-Content-Type-Options: nosniff\r\n")
                .Append("Referrer-Policy: no-referrer\r\n")
                .Append("X-Frame-Options: DENY\r\n")
                .Append("Content-Security-Policy: ").Append(Csp).Append("\r\n")
                .Append("Connection: ").Append(keepAlive ? "keep-alive" : "close").Append("\r\n");
            if (response.Status == 429) head.Append("Retry-After: 60\r\n");
            head.Append("\r\n");

            byte[] headBytes = Encoding.ASCII.GetBytes(head.ToString());
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            writeCts.CancelAfter(RequestTimeout);
            await stream.WriteAsync(headBytes, writeCts.Token).ConfigureAwait(false);
            if (!headOnly)
                await stream.WriteAsync(response.Body, writeCts.Token).ConfigureAwait(false);
        }

        // This PC's addresses, read once and again whenever Windows reports a change (reading them takes tens of ms)
        private static IPAddress[] _rankedAddresses = Array.Empty<IPAddress>();
        private static HashSet<IPAddress> _allAddresses = new();

        static PhoneRemoteServer()
        {
            RefreshAddresses();
            NetworkChange.NetworkAddressChanged += (_, _) => RefreshAddresses();
        }

        /// <summary>This PC's addresses a phone on the same network can reach, best first (Wi-Fi/Ethernet with a
        /// gateway, then other private addresses, then VPNs such as Tailscale). Cached: cheap on any thread.</summary>
        public static IReadOnlyList<IPAddress> LocalAddresses() => Volatile.Read(ref _rankedAddresses);

        private static void RefreshAddresses()
        {
            var found = new List<(IPAddress address, int rank)>();
            var all = new HashSet<IPAddress>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    IPInterfaceProperties props;
                    try { props = nic.GetIPProperties(); } catch (NetworkInformationException) { continue; }
                    foreach (var unicast in props.UnicastAddresses) all.Add(unicast.Address);

                    if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                    bool gateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                                                   && !g.Address.Equals(IPAddress.Any));
                    bool physical = nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
                                    or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT;

                    foreach (var unicast in props.UnicastAddresses)
                    {
                        var address = unicast.Address;
                        if (address.AddressFamily != AddressFamily.InterNetwork || !IsLocalNetwork(address) || IPAddress.IsLoopback(address))
                            continue;
                        byte[] b = address.GetAddressBytes();
                        if (b[0] == 169 && b[1] == 254) continue;   // no DHCP answer: unreachable
                        bool vpn = b[0] == 100;
                        int rank = vpn ? 3 : gateway && physical ? 0 : gateway ? 1 : 2;
                        found.Add((address, rank));
                    }
                }
            }
            catch (NetworkInformationException)
            {
            }
            Volatile.Write(ref _rankedAddresses, found.OrderBy(f => f.rank).Select(f => f.address).Distinct().ToArray());
            Volatile.Write(ref _allAddresses, all);
        }
    }
}
