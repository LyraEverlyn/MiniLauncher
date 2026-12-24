using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

namespace MiniLauncher.Services
{
    /// <summary>
    /// A local HTTP/HTTPS proxy on 127.0.0.1 that the launcher routes the game's traffic through (by setting
    /// the game process's http_proxy/https_proxy environment variables). It allows or blocks each connection
    /// by the target host, using <see cref="HostFilter"/>, and so stops the game from downloading a payload
    /// from an attacker's host — without touching the game process, so there is no anti-cheat / ban risk.
    ///
    /// For HTTPS it reads only the CONNECT line (the target host in clear text) and tunnels the encrypted
    /// bytes through unchanged when allowed; it never decrypts TLS and needs no certificate. For plain HTTP it
    /// reads the request's Host and forwards it when allowed.
    ///
    /// This only works if the game honours the proxy environment variables (libcurl does by default). If the
    /// game ignores them, the proxy simply sees no traffic — it fails open, never breaking the game.
    /// </summary>
    public sealed class GameProxy : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly HostFilter _filter;
        private readonly Action<string> _log;
        private readonly Action<string>? _onBlocked;
        private readonly CancellationTokenSource _cts = new();
        private readonly HashSet<string> _blocked = [];
        private readonly object _lock = new();
        private readonly HashSet<string> _strictBlocked = [];
        private readonly HashSet<string> _seen = [];
        private readonly Queue<string> _recent = new(); // rolling log of the last requests, for incident evidence
        private readonly Dictionary<TcpClient, string> _upstreams = [];
        private readonly HashSet<string> _allowedThisSession = new(StringComparer.OrdinalIgnoreCase);
        private volatile IReadOnlyList<IpRange>? _strictRanges;
        private volatile bool _officialOnly;
        private int _connections;

        public int Port { get; }

        /// <summary>Hosts that were blocked, each once, for reporting.</summary>
        public IReadOnlyCollection<string> BlockedHosts
        {
            get { lock (_lock) return _blocked.ToArray(); }
        }

        /// <summary>How many connections the proxy accepted — 0 means the game did not use it.</summary>
        public int ConnectionCount => Volatile.Read(ref _connections);

        // When true, the game's own telemetry / device-info hosts are refused regardless of the allow/deny mode.
        // Toggleable at runtime so the player can turn it off if the game ever misbehaves without it.
        public bool BlockTelemetry { get; set; } = true;

        // Opt-in "reduce" mode: refuse the team-invite / friend push channel. The push gateway address is fetched
        // from a "/minilb/" endpoint (alloc + rpc), after which the game opens a RAW socket to the returned
        // gateway. A live trace showed the alloc does NOT always use port 19601 — the gateway host:port is
        // server-supplied and changed to 101.44.163.69:19701 — so matching the port alone misses it. We therefore
        // refuse any request whose PATH is under "/minilb/" (on any host/port), which is the stable signal. The
        // raw gateway socket itself (19701/19702) is plain TCP this proxy never sees; a WFP firewall
        // (<see cref="InviteGatewayFirewall"/>) blocks those ports as a backup. DEFAULT OFF.
        public bool BlockInviteChannel { get; set; }

        /// <summary>
        /// While the invite channel is refused, still answer the one call that loads the friend list. Friend
        /// details and status, which the game may run as code, arrive over the push channel and stay refused.
        /// </summary>
        public bool AllowFriendList { get; set; }

        // Kept as a secondary signal (belt-and-suspenders with the path match). The raw gateway ports the game
        // dials directly are blocked at the WFP layer, not here, since the proxy never sees those sockets.
        public static readonly int[] InvitePorts = { 19601 };
        public static readonly int[] RawGatewayPorts = { 19701, 19702 };

        // The push-channel allocation/RPC endpoints all sit under this path; matching it catches the channel
        // whatever host or port the server hands out.
        public static bool IsInvitePath(string? path) =>
            !string.IsNullOrEmpty(path) && (path.Contains("/minilb/", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/minigate/gate", StringComparison.OrdinalIgnoreCase)); // the push socket itself

        private static readonly HostFilter OfficialFilter = HostFilter.OfficialOnly();

        /// <summary>Raised the first time a host is refused only because it is not an official server.</summary>
        public Action<string>? OnUnlisted { get; set; }

        /// <summary>
        /// Refuse every host that is not an official game server, instead of only the known payload hosts. This
        /// catches a payload on a host nobody has listed yet. Can be switched during play; switching it on closes
        /// open connections it no longer permits.
        /// </summary>
        public bool OfficialOnly
        {
            get => _officialOnly;
            set
            {
                _officialOnly = value;
                if (!value) return;
                TcpClient[] drop;
                lock (_lock)
                    drop = _upstreams.Where(u => Judge(u.Value) != Verdict.Allowed).Select(u => u.Key).ToArray();
                foreach (var client in drop) client.Dispose();
            }
        }

        /// <summary>
        /// Permits one unlisted host until the launcher closes. A known payload host stays refused.
        /// </summary>
        public void AllowForSession(string host)
        {
            lock (_lock) _allowedThisSession.Add(Normalize(host));
        }

        private enum Verdict { Allowed, PayloadHost, NotOfficial }

        private static string Normalize(string host) => host.Trim().TrimEnd('.').ToLowerInvariant();

        private Verdict Judge(string host)
        {
            if (!_filter.IsAllowed(host)) return Verdict.PayloadHost;
            if (!_officialOnly || OfficialFilter.IsAllowed(host)) return Verdict.Allowed;
            lock (_lock)
                return _allowedThisSession.Contains(Normalize(host)) ? Verdict.Allowed : Verdict.NotOfficial;
        }

        // Applies the host rules and records a refusal. A known payload host counts as an attack (onBlocked). An
        // unlisted one does not: it may be a harmless third party, so it is refused without closing the game.
        private bool Refuses(string host, string request)
        {
            switch (Judge(host))
            {
                case Verdict.PayloadHost:
                    Block(host, request);
                    return true;
                case Verdict.NotOfficial:
                    bool isNew;
                    lock (_lock) isNew = _blocked.Add(host);
                    if (isNew)
                    {
                        _log($"NOT OFFICIAL, REFUSED {request}");
                        OnUnlisted?.Invoke(host);
                    }
                    return true;
                default:
                    return false;
            }
        }

        /// <param name="onBlocked">Called with the host each time a connection is blocked (watchdog hook).</param>
        public GameProxy(HostFilter filter, Action<string> log, Action<string>? onBlocked = null, bool blockTelemetry = true)
        {
            _filter = filter;
            _log = log;
            _onBlocked = onBlocked;
            BlockTelemetry = blockTelemetry;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        /// <summary>
        /// While the strict firewall is on, the ranges the game may reach; null when it is off. The firewall only
        /// sees the game talking to this proxy on loopback, so the proxy has to apply the same limit itself or it
        /// would be a way around it. Hosts under the official domains are permitted by name, because their CDN
        /// addresses change. Setting this closes open connections that are no longer permitted.
        /// </summary>
        public IReadOnlyList<IpRange>? StrictRanges
        {
            get => _strictRanges;
            set
            {
                _strictRanges = value;
                if (value == null) return;
                TcpClient[] drop;
                lock (_lock)
                    drop = _upstreams.Where(u => !IsStrictAllowed(value, u.Value, RemoteAddress(u.Key)))
                                     .Select(u => u.Key).ToArray();
                foreach (var client in drop) client.Dispose();
            }
        }

        private static readonly HostFilter Official = new(HostFilter.OfficialHosts, allowlist: true);

        private static bool IsStrictAllowed(IReadOnlyList<IpRange> ranges, string host, IPAddress? address)
        {
            if (Official.IsAllowed(host)) return true;
            if (address is { IsIPv4MappedToIPv6: true }) address = address.MapToIPv4();
            return address != null && IpAllowlist.IsAllowed(ranges, address);
        }

        private static IPAddress? RemoteAddress(TcpClient client)
        {
            try { return (client.Client?.RemoteEndPoint as IPEndPoint)?.Address; }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return null; }
        }

        /// <summary>Connects to an allowed host, or returns null when it is unreachable or strict mode refuses it.</summary>
        private async Task<TcpClient?> ConnectUpstreamAsync(string host, int port)
        {
            bool isNew;
            lock (_lock) isNew = _seen.Add($"{host}:{port}");

            var upstream = new TcpClient();
            try
            {
                IPAddress[] addresses = await Dns.GetHostAddressesAsync(host.Trim('[', ']'), _cts.Token);
                if (isNew) _log($"NET {host}:{port} -> {string.Join(", ", addresses.Take(4).Select(a => a.ToString()))}");
                if (_strictRanges is { } ranges)
                {
                    addresses = addresses.Where(a => IsStrictAllowed(ranges, host, a)).ToArray();
                    if (addresses.Length == 0)
                    {
                        lock (_lock) isNew = _strictBlocked.Add(host);
                        if (isNew) _log($"STRICT BLOCKED {host}:{port} (proxy)");
                        upstream.Dispose();
                        return null;
                    }
                }
                await upstream.ConnectAsync(addresses, port, _cts.Token);
                upstream.NoDelay = true;
                lock (_lock) _upstreams[upstream] = host;
                // Strict mode may have been turned on while this was connecting.
                if (_strictRanges is { } now && !IsStrictAllowed(now, host, RemoteAddress(upstream)))
                {
                    Release(upstream);
                    return null;
                }
                return upstream;
            }
            catch
            {
                if (isNew) _log($"NET {host}:{port} could not be reached");
                Release(upstream);
                return null;
            }
        }

        private void Release(TcpClient upstream)
        {
            lock (_lock) _upstreams.Remove(upstream);
            upstream.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch (OperationCanceledException) { return; }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { continue; }

                Interlocked.Increment(ref _connections);
                _ = HandleAsync(client);
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    var stream = client.GetStream();
                    var (requestLine, headerBytes) = await ReadHeadAsync(stream, _cts.Token);
                    if (requestLine == null) return;

                    string[] parts = requestLine.Split(' ');
                    if (parts.Length < 2) return;
                    string method = parts[0];

                    bool isConnect = method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase);
                    // Keep a short, privacy-safe history of what the game asked for, so that when a blocked host
                    // forces a kill we can dump the requests that led up to it and find where the payload came
                    // from. For HTTPS we only see the CONNECT host:port (the path is encrypted); for plain HTTP we
                    // see the full URL, with sensitive query values redacted. Telemetry requests are left out —
                    // they fire constantly and would crowd the useful entries out of the short history.
                    string recordHost = isConnect
                        ? SplitHostPort(parts[1], 443).Item1
                        : (Uri.TryCreate(parts[1], UriKind.Absolute, out var ru) ? ru.Host : "");
                    if (!HostFilter.IsTelemetry(recordHost))
                        RecordRequest($"{method} {(isConnect ? parts[1] : SanitizeUrl(parts[1]))}");

                    if (isConnect)
                        await HandleConnectAsync(stream, parts[1]);
                    else
                        await HandlePlainAsync(stream, parts[1], headerBytes);
                }
                catch (IOException) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            }
        }

        // HTTPS: "CONNECT host:443 HTTP/1.1". Tunnel the encrypted bytes if the host is allowed.
        private async Task HandleConnectAsync(NetworkStream client, string target)
        {
            var (host, port) = SplitHostPort(target, 443);
            if (BlockTelemetry && HostFilter.IsTelemetry(host))
            {
                RecordTelemetryBlock(host);
                await WriteAsync(client, "HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n");
                return;
            }
            // HTTPS can't show the path, so fall back to the port here (alloc/gateway ports). A CONNECT to a raw
            // gateway port through the proxy is refused too; the raw-socket case is caught by the WFP backup.
            if (BlockInviteChannel && (InvitePorts.Contains(port) || RawGatewayPorts.Contains(port)))
            {
                RecordInviteBlock(host, port);
                await WriteAsync(client, "HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n");
                return;
            }
            if (Refuses(host, $"CONNECT {host}:{port}"))
            {
                await WriteAsync(client, "HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n");
                return;
            }

            var upstream = await ConnectUpstreamAsync(host, port);
            if (upstream == null)
            {
                await WriteAsync(client, "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n");
                return;
            }

            try
            {
                await WriteAsync(client, "HTTP/1.1 200 Connection Established\r\n\r\n");
                await PumpAsync(client, upstream.GetStream(), $"{host}:{port}");
            }
            finally { Release(upstream); }
        }

        // Plain HTTP: proxy form "GET http://host/path HTTP/1.1". Forward the raw request if the host is allowed.
        private async Task HandlePlainAsync(NetworkStream client, string target, byte[] headBytes)
        {
            string host;
            int port = 80;
            string path = "";
            if (Uri.TryCreate(target, UriKind.Absolute, out var uri))
            {
                host = uri.Host;
                port = uri.Port > 0 ? uri.Port : 80;
                path = uri.AbsolutePath;
            }
            else
            {
                host = HeaderValue(headBytes, "Host") ?? "";
                (host, port) = SplitHostPort(host, 80);
                // origin-form request line "GET /path HTTP/1.1" — the path is the target itself
                if (target.StartsWith('/')) path = target;
            }

            if (host.Length == 0) return;
            if (BlockTelemetry && HostFilter.IsTelemetry(host))
            {
                RecordTelemetryBlock(host);
                await WriteAsync(client, "HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n");
                return;
            }
            if (BlockInviteChannel && (IsInvitePath(path) || InvitePorts.Contains(port)))
            {
                if (AllowFriendList && uri != null && target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    && ChatpushRpc.Read(uri) is { } call)
                {
                    await AnswerFriendCallAsync(client, uri, call);
                    return;
                }
                RecordInviteBlock(host, port, IsInvitePath(path) ? path : null);
                await WriteAsync(client, "HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n");
                return;
            }
            if (Refuses(host, $"http://{host}:{port}{path}"))
            {
                await WriteAsync(client, "HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n");
                return;
            }

            var upstream = await ConnectUpstreamAsync(host, port);
            if (upstream == null)
            {
                await WriteAsync(client, "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n");
                return;
            }

            try
            {
                var up = upstream.GetStream();
                // Force "Connection: close" so the game cannot reuse this connection for a later request that we
                // would NOT inspect (we read only the first request, then pump raw bytes). Without this a
                // keep-alive could smuggle a /minilb/ or telemetry request past the filters on a second request.
                await up.WriteAsync(ForceConnectionClose(headBytes), _cts.Token);
                await PumpAsync(client, up);
            }
            finally { Release(upstream); }
        }

        // Fetches the friend list itself and passes on a cleaned copy. Every other friend call gets a "failed" answer
        // in the game's own format, because a bare 403 stops the game's friend-list code half way.
        private async Task AnswerFriendCallAsync(NetworkStream client, Uri url, ChatpushRpc call)
        {
            string answer = call.FailureAnswer();
            if (!call.IsFriendList)
                RecordInviteBlock(url.Host, url.Port, $"{url.AbsolutePath} {call.Method}");
            else if (!Refuses(url.Host, $"http://{url.Host}:{url.Port}{url.AbsolutePath}"))
            {
                string? list = null;
                try { list = call.CleanFriendList(await FetchAsync(url)); }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
                {
                    _log($"FRIEND LIST could not be fetched: {ex.Message}");
                }
                if (list != null) answer = list;
                _log(list != null ? "FRIEND LIST passed to the game (status and invites still refused)"
                                  : "FRIEND LIST not passed: no readable answer");
            }
            await WriteAsync(client, "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n" +
                $"Content-Length: {answer.Length}\r\nConnection: close\r\n\r\n{answer}");
        }

        private async Task<string> FetchAsync(Uri url)
        {
            // UseProxy = false: the launcher's own http_proxy variable points back at this proxy.
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                ConnectCallback = async (context, _) =>
                    (await ConnectUpstreamAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port))?.GetStream()
                        ?? throw new IOException("the server could not be reached"),
            };
            using var http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(15),
                MaxResponseContentBufferSize = 4 * 1024 * 1024,
            };
            return await http.GetStringAsync(url, _cts.Token);
        }

        // Read up to the end of the HTTP header block (CRLFCRLF), returning the first line and the raw bytes.
        private static async Task<(string?, byte[])> ReadHeadAsync(NetworkStream stream, CancellationToken token)
        {
            var buffer = new List<byte>(1024);
            var one = new byte[1];
            int matched = 0;
            while (buffer.Count < 16384)
            {
                int read = await stream.ReadAsync(one, token);
                if (read == 0) break;
                buffer.Add(one[0]);
                matched = one[0] == "\r\n\r\n"[matched] ? matched + 1 : (one[0] == '\r' ? 1 : 0);
                if (matched == 4) break;
            }
            byte[] bytes = buffer.ToArray();
            int lineEnd = Array.IndexOf(bytes, (byte)'\r');
            string? line = lineEnd > 0 ? Encoding.ASCII.GetString(bytes, 0, lineEnd) : null;
            return (line, bytes);
        }

        // Rewrite an already-read HTTP request header block so the connection is not kept alive. Only the header
        // lines are touched; any request body (which is NOT in headBytes — we stop reading at CRLFCRLF) streams
        // through the pump unchanged, so Content-Length stays correct.
        private static byte[] ForceConnectionClose(byte[] headBytes)
        {
            string text = Encoding.ASCII.GetString(headBytes);
            int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0) return headBytes; // malformed; leave untouched
            string[] lines = text[..end].Split("\r\n");
            var kept = new List<string>();
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0 && (lines[i].StartsWith("Connection:", StringComparison.OrdinalIgnoreCase) ||
                              lines[i].StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase)))
                    continue;
                kept.Add(lines[i]);
            }
            kept.Add("Connection: close");
            return Encoding.ASCII.GetBytes(string.Join("\r\n", kept) + "\r\n\r\n");
        }

        private static string? HeaderValue(byte[] headBytes, string name)
        {
            foreach (string line in Encoding.ASCII.GetString(headBytes).Split("\r\n"))
            {
                int colon = line.IndexOf(':');
                if (colon > 0 && line[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    return line[(colon + 1)..].Trim();
            }
            return null;
        }

        private static (string, int) SplitHostPort(string value, int defaultPort)
        {
            // IPv6 literal: [::1]:443
            if (value.StartsWith('['))
            {
                int close = value.IndexOf(']');
                if (close > 0)
                {
                    string h = value[..(close + 1)];
                    int p = value.Length > close + 1 && value[close + 1] == ':'
                        ? int.Parse(value[(close + 2)..]) : defaultPort;
                    return (h, p);
                }
            }
            int colon = value.LastIndexOf(':');
            if (colon > 0 && int.TryParse(value[(colon + 1)..], out int port))
                return (value[..colon], port);
            return (value, defaultPort);
        }

        private static async Task WriteAsync(NetworkStream stream, string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            await stream.WriteAsync(bytes);
        }

        // Copy bytes both ways until either side closes.
        private async Task PumpAsync(NetworkStream a, NetworkStream b, string? tunnel = null)
        {
            var one = tunnel == null ? CopyAsync(a, b) : CopyCheckingServerNameAsync(a, b, tunnel);
            var two = CopyAsync(b, a);
            await Task.WhenAny(one, two);
        }

        private async Task CopyAsync(NetworkStream from, NetworkStream to)
        {
            var buffer = new byte[16384];
            try
            {
                while (true)
                {
                    int read = await from.ReadAsync(buffer, _cts.Token);
                    if (read == 0) break;
                    await to.WriteAsync(buffer.AsMemory(0, read), _cts.Token);
                }
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        }

        // Client side of an HTTPS tunnel. The name in the TLS greeting must pass the same rules as the name in the
        // CONNECT line; otherwise the game could ask for an allowed host (or address) and then talk to another
        // site behind the same CDN. Only the client's direction waits, so a server that speaks first still works.
        private async Task CopyCheckingServerNameAsync(NetworkStream client, NetworkStream upstream, string tunnel)
        {
            var head = new byte[TlsClientHello.MaxLength];
            int length = 0;
            try
            {
                while (true)
                {
                    int read = await client.ReadAsync(head.AsMemory(length), _cts.Token);
                    if (read == 0) return;
                    length += read;
                    if (!TlsClientHello.TryRead(head.AsSpan(0, length), out string? name))
                    {
                        if (length < head.Length) continue; // the greeting is still arriving
                        _log($"TLS greeting too long to check, REFUSED {tunnel}");
                        return;
                    }
                    if (name == null) break; // not TLS, or no name sent
                    if (HostFilter.IsTelemetry(name) && BlockTelemetry)
                    {
                        RecordTelemetryBlock(name);
                        return;
                    }
                    if (Judge(name) == Verdict.Allowed) break;
                    string request = $"TLS name {name} inside the tunnel to {tunnel}";
                    RecordRequest(request); // before the refusal, which saves the history as evidence
                    Refuses(name, request);
                    return;
                }
                await upstream.WriteAsync(head.AsMemory(0, length), _cts.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                                          or ObjectDisposedException) { return; }
            await CopyAsync(client, upstream);
        }

        // The last requests the game made through the proxy, oldest first — written to the evidence folder when a
        // blocked host forces a kill, so the request(s) that led to the payload fetch can be identified.
        public IReadOnlyList<string> RecentRequests()
        {
            lock (_lock) return _recent.ToArray();
        }

        private void RecordRequest(string entry)
        {
            string line = $"{DateTime.Now:HH:mm:ss.fff}  {entry}";
            lock (_lock)
            {
                _recent.Enqueue(line);
                while (_recent.Count > 50) _recent.Dequeue();
            }
        }

        // Keep the path, but redact the VALUE of any query parameter whose name looks like a secret (token, sign,
        // session, password, …) so the evidence file never records the game's own credentials.
        internal static string SanitizeUrl(string target)
        {
            int q = target.IndexOf('?');
            if (q < 0) return target;
            string query = target[(q + 1)..];
            var cleaned = query.Split('&').Select(pair =>
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) return pair;
                return IsSensitiveKey(pair[..eq]) ? pair[..eq] + "=***" : pair;
            });
            return target[..q] + "?" + string.Join("&", cleaned);
        }

        private static bool IsSensitiveKey(string key)
        {
            key = key.ToLowerInvariant();
            foreach (string s in new[] { "token", "auth", "sign", "secret", "passwd", "password", "pwd",
                                         "ticket", "session", "sessionid", "sig", "credential", "s7" })
                if (key.Contains(s)) return true;
            return false;
        }

        private void Block(string host, string request)
        {
            bool isNew;
            lock (_lock) isNew = _blocked.Add(host);
            if (isNew) _log($"NET BLOCKED {request}");
            _onBlocked?.Invoke(host);
        }

        // Telemetry is refused but is NOT an attack, so it must not trip the kill-on-blocked-host callback — just
        // record it (for the end-of-play summary) and log it. The game keeps running.
        private void RecordTelemetryBlock(string host)
        {
            bool isNew;
            lock (_lock) isNew = _blocked.Add(host);
            if (isNew) _log($"TELEMETRY BLOCKED {host} (device-info report; game not closed)");
        }

        // The invite/friend push channel is refused by choice, not because it is an attack, so like telemetry it
        // must not trip the kill callback — just record and log. The game keeps running.
        private void RecordInviteBlock(string host, int port, string? path = null)
        {
            string where = $"{host}:{port}{(path != null ? path : "")}";
            bool isNew;
            lock (_lock) isNew = _blocked.Add(where);
            if (isNew) _log($"INVITE CHANNEL BLOCKED {where} (team-invite/friend push; game not closed)");
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }
}
