using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace MiniLauncher.Services
{
    /// <summary>
    /// A local HTTP/HTTPS proxy on 127.0.0.1 that the launcher routes the game's traffic through (by setting
    /// the game process's http_proxy/https_proxy environment variables). It allows or blocks each connection
    /// by the target host, using <see cref="ConnectionPolicy"/>, and so stops the game from downloading a payload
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
        private readonly ConnectionPolicy _policy;
        private readonly UpstreamConnector _upstreams;
        private readonly FriendListRelay _friends;
        private readonly RequestHistory _history = new();
        private readonly FailedRequests _failed;
        private readonly LoadCounter _loads;
        private readonly LogSink _log;
        private readonly Action<string>? _onBlocked;
        private readonly CancellationTokenSource _cts = new();
        private readonly HashSet<string> _blocked = [];
        private readonly HashSet<string> _unexpected = [];
        private int _connections;

        /// <param name="onBlocked">Called with the host each time a payload host is blocked (watchdog hook).</param>
        public GameProxy(HostFilter filter, LogSink log, Action<string>? onBlocked = null, bool blockTelemetry = true)
        {
            _policy = new ConnectionPolicy(filter);
            _upstreams = new UpstreamConnector(log);
            _friends = new FriendListRelay(_policy, _upstreams, Report, log);
            _log = log;
            _failed = new FailedRequests(log);
            _loads = new LoadCounter(log);
            _onBlocked = onBlocked;
            BlockTelemetry = blockTelemetry;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        public int Port { get; }

        /// <summary>Hosts that were blocked, each once, for reporting.</summary>
        public IReadOnlyCollection<string> BlockedHosts
        {
            get { lock (_blocked) return _blocked.ToArray(); }
        }

        /// <summary>The part of <see cref="BlockedHosts"/> worth telling the player about.</summary>
        /// <seealso cref="Refusal.IsUnexpected"/>
        public IReadOnlyCollection<string> UnexpectedHosts
        {
            get { lock (_blocked) return _unexpected.ToArray(); }
        }

        /// <summary>How many connections the proxy accepted — 0 means the game did not use it.</summary>
        public int ConnectionCount => Volatile.Read(ref _connections);

        /// <summary>The last requests the game made, oldest first — saved as evidence when a blocked host is hit.</summary>
        public IReadOnlyList<string> RecentRequests() => _history.Entries;

        /// <summary>Raised the first time a host is refused only because it is not an official server.</summary>
        public Action<string>? OnUnlisted { get; set; }

        // The switches below can all be changed during play.

        /// <inheritdoc cref="TelemetryRule"/>
        public bool BlockTelemetry { get => _policy.Telemetry.Enabled; set => _policy.Telemetry.Enabled = value; }

        /// <inheritdoc cref="InviteChannelRule"/>
        public bool BlockInviteChannel { get => _policy.Invites.Enabled; set => _policy.Invites.Enabled = value; }

        /// <summary>While the invite channel is refused, still answer the one call that loads the friend list.</summary>
        public bool AllowFriendList { get; set; }

        /// <summary>
        /// Refuse every host that is not an official game server. Switching it on closes open connections it no
        /// longer permits.
        /// </summary>
        public bool OfficialOnly
        {
            get => _policy.OfficialOnly.Enabled;
            set
            {
                _policy.OfficialOnly.Enabled = value;
                if (value) _upstreams.CloseUnless(_policy.PermitsHost);
            }
        }

        /// <summary>Permits one unlisted host until the launcher closes. A known payload host stays refused.</summary>
        public void AllowForSession(string host) => _policy.OfficialOnly.AllowForSession(host);

        /// <inheritdoc cref="UpstreamConnector.StrictRanges"/>
        public IReadOnlyList<IpRange>? StrictRanges
        {
            get => _upstreams.StrictRanges;
            set => _upstreams.StrictRanges = value;
        }

        // Records a refusal. Only a payload host counts as an attack; it is reported every time, the rest once.
        private void Report(Refusal refusal)
        {
            bool isNew;
            lock (_blocked)
            {
                isNew = _blocked.Add(refusal.Target);
                if (refusal.IsUnexpected) _unexpected.Add(refusal.Target);
            }
            if (isNew) _log(refusal.Kind switch
            {
                RefusalKind.PayloadHost => LogKind.Attack,
                RefusalKind.NotOfficial => LogKind.Warning,
                _ => LogKind.Network,
            }, refusal.LogLine);
            if (refusal.Kind == RefusalKind.PayloadHost) _onBlocked?.Invoke(refusal.Target);
            else if (refusal.Kind == RefusalKind.NotOfficial && isNew) OnUnlisted?.Invoke(refusal.Target);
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
                    var (requestLine, head) = await HttpHead.ReadAsync(stream, _cts.Token);
                    if (requestLine == null) return;

                    string[] parts = requestLine.Split(' ');
                    if (parts.Length < 2) return;
                    if (parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                        await HandleConnectAsync(stream, parts[0], parts[1]);
                    else
                        await HandlePlainAsync(stream, parts[0], parts[1], head);
                }
                catch (IOException) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            }
        }

        // Telemetry requests are left out of the history — they fire constantly and would crowd the useful entries out.
        private void Remember(string host, string entry)
        {
            if (!HostFilter.IsTelemetry(host)) _history.Add(entry);
        }

        // HTTPS: "CONNECT host:443 HTTP/1.1". Tunnel the encrypted bytes if the host is allowed.
        private async Task HandleConnectAsync(NetworkStream client, string method, string target)
        {
            var (host, port) = HttpHead.SplitHostPort(target, 443);
            Remember(host, $"{method} {target}");
            if (_policy.Check(new(RequestKind.Tunnel, host, port, "", $"CONNECT {host}:{port}")) is { } refusal)
            {
                Report(refusal);
                await HttpHead.WriteAsync(client, HttpHead.Forbidden);
                return;
            }

            var watch = Stopwatch.StartNew();
            var upstream = await _upstreams.ConnectAsync(host, port, _cts.Token);
            if (upstream == null)
            {
                _failed.Add(new GameRequest($"{host}:{port}", null), "no connection", watch.Elapsed);
                await HttpHead.WriteAsync(client, HttpHead.BadGateway);
                return;
            }

            try
            {
                await HttpHead.WriteAsync(client, "HTTP/1.1 200 Connection Established\r\n\r\n");
                var server = upstream.GetStream();
                await Task.WhenAny(CopyCheckingServerNameAsync(client, server, $"{host}:{port}"), CopyAsync(server, client));
            }
            finally { _upstreams.Release(upstream); }
        }

        // Plain HTTP: proxy form "GET http://host/path HTTP/1.1". Forward the raw request if the host is allowed.
        private async Task HandlePlainAsync(NetworkStream client, string method, string target, byte[] head)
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
                (host, port) = HttpHead.SplitHostPort(HttpHead.HeaderValue(head, "Host") ?? "", 80);
                // origin-form request line "GET /path HTTP/1.1" — the path is the target itself
                if (target.StartsWith('/')) path = target;
            }
            Remember(uri?.Host ?? "", $"{method} {RequestHistory.SanitizeUrl(target)}");

            if (host.Length == 0) return;
            if (_policy.Check(new(RequestKind.PlainHttp, host, port, path, $"http://{host}:{port}{path}")) is { } refusal)
            {
                if (refusal.Kind == RefusalKind.InviteChannel && AllowFriendList && uri != null
                    && target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && ChatpushRpc.Read(uri) is { } call)
                {
                    await HttpHead.WriteAsync(client, await _friends.AnswerAsync(uri, call, _cts.Token));
                    return;
                }
                Report(refusal);
                await HttpHead.WriteAsync(client, HttpHead.Forbidden);
                return;
            }

            var request = GameRequest.Read(host, port, target);
            var watch = Stopwatch.StartNew();
            var upstream = await _upstreams.ConnectAsync(host, port, _cts.Token);
            if (upstream == null)
            {
                _failed.Add(request, "no connection", watch.Elapsed);
                _loads.Add(request, failed: true);
                await HttpHead.WriteAsync(client, HttpHead.BadGateway);
                return;
            }

            var reply = new ReplyWatcher();
            try
            {
                var server = upstream.GetStream();
                // Force "Connection: close" so the game cannot reuse this connection for a later request that we
                // would NOT inspect (we read only the first request, then pump raw bytes). Without this a
                // keep-alive could smuggle a /minilb/ or telemetry request past the filters on a second request.
                await server.WriteAsync(HttpHead.ForceConnectionClose(head), _cts.Token);
                await Task.WhenAny(CopyAsync(client, server), CopyAsync(server, client, reply));
            }
            finally
            {
                _upstreams.Release(upstream);
                // Requests cut off because the game or the launcher is closing did not fail.
                if (!_cts.IsCancellationRequested)
                {
                    string? reason = reply.Failure();
                    if (reason != null) _failed.Add(request, reason, watch.Elapsed);
                    _loads.Add(request, failed: reason != null);
                }
            }
        }

        // Copies one direction until it closes; the caller stops when either direction has.
        private async Task CopyAsync(NetworkStream from, NetworkStream to, ReplyWatcher? watcher = null)
        {
            var buffer = new byte[16384];
            try
            {
                while (true)
                {
                    int read = await from.ReadAsync(buffer, _cts.Token);
                    if (read == 0) break;
                    watcher?.Add(buffer.AsSpan(0, read));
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
                        _log.Warn($"TLS greeting too long to check, REFUSED {tunnel}");
                        return;
                    }
                    if (name == null) break; // not TLS, or no name sent
                    var request = new ConnectionRequest(RequestKind.TlsName, name, 0, "", $"TLS name {name} inside the tunnel to {tunnel}");
                    if (_policy.Check(request) is not { } refusal) break;
                    if (refusal.Kind != RefusalKind.Telemetry)
                        _history.Add(request.Text); // before the report, which saves the history as evidence
                    Report(refusal);
                    return;
                }
                await upstream.WriteAsync(head.AsMemory(0, length), _cts.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                                          or ObjectDisposedException) { return; }
            await CopyAsync(client, upstream);
        }

        public void Dispose()
        {
            _cts.Cancel();
            _failed.Flush();
            _loads.Flush();
            _listener.Stop();
            _cts.Dispose();
        }
    }
}
