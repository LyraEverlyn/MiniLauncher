using System.IO;
using System.Net;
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
        private readonly Dictionary<TcpClient, string> _upstreams = [];
        private volatile IReadOnlyList<IpRange>? _strictRanges;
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

        // Opt-in "reduce" mode: refuse the team-invite / friend push channel. The push gateway is allocated over
        // HTTP on port 19601 (ChatPushWebSocketConn -> /minilb/alloc), so refusing that port stops the gateway
        // being set up. DEFAULT OFF — turning it on means no invites and possibly no friend-online status. It is a
        // partial defence (the invite RCE path has others), hence a reduce switch, not a full block.
        public bool BlockInviteChannel { get; set; }

        // Only port 19601 (the HTTP alloc) is visible to this HTTP/HTTPS proxy, so that is all it can refuse — and
        // per the trace, no alloc reply means no gateway URL. The raw ws gateways 19701/19702 are plain TCP the
        // proxy never sees; blocking those is a strict-firewall (WFP) job, not done here (documented follow-up).
        public static readonly int[] InvitePorts = { 19601 };
        public static readonly int[] RawGatewayPorts = { 19701, 19702 };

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
            if (isNew) _log($"NET {host}:{port}");

            var upstream = new TcpClient();
            try
            {
                IPAddress[] addresses = await Dns.GetHostAddressesAsync(host.Trim('[', ']'), _cts.Token);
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

                    if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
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
            if (BlockInviteChannel && InvitePorts.Contains(port))
            {
                RecordInviteBlock(host, port);
                await WriteAsync(client, "HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n");
                return;
            }
            if (!_filter.IsAllowed(host))
            {
                Block(host);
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
                await PumpAsync(client, upstream.GetStream());
            }
            finally { Release(upstream); }
        }

        // Plain HTTP: proxy form "GET http://host/path HTTP/1.1". Forward the raw request if the host is allowed.
        private async Task HandlePlainAsync(NetworkStream client, string target, byte[] headBytes)
        {
            string host;
            int port = 80;
            if (Uri.TryCreate(target, UriKind.Absolute, out var uri))
            {
                host = uri.Host;
                port = uri.Port > 0 ? uri.Port : 80;
            }
            else
            {
                host = HeaderValue(headBytes, "Host") ?? "";
                (host, port) = SplitHostPort(host, 80);
            }

            if (host.Length == 0) return;
            if (BlockTelemetry && HostFilter.IsTelemetry(host))
            {
                RecordTelemetryBlock(host);
                await WriteAsync(client, "HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n");
                return;
            }
            if (BlockInviteChannel && InvitePorts.Contains(port))
            {
                RecordInviteBlock(host, port);
                await WriteAsync(client, "HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n");
                return;
            }
            if (!_filter.IsAllowed(host))
            {
                Block(host);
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
                await up.WriteAsync(headBytes, _cts.Token); // replay the request bytes already read
                await PumpAsync(client, up);
            }
            finally { Release(upstream); }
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
        private async Task PumpAsync(NetworkStream a, NetworkStream b)
        {
            var one = CopyAsync(a, b);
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

        private void Block(string host)
        {
            bool isNew;
            lock (_lock) isNew = _blocked.Add(host);
            if (isNew) _log($"NET BLOCKED {host}");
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
        private void RecordInviteBlock(string host, int port)
        {
            string key = $"{host}:{port}";
            bool isNew;
            lock (_lock) isNew = _blocked.Add(key);
            if (isNew) _log($"INVITE CHANNEL BLOCKED {key} (team-invite/friend push; game not closed)");
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }
}
