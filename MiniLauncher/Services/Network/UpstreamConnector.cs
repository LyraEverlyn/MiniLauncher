using System.Net;
using System.Net.Sockets;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Opens the proxy's connections to the game's servers, applies the strict firewall's address limit to them, and
    /// keeps track of the open ones so they can be closed when a rule is tightened during play.
    /// </summary>
    internal sealed class UpstreamConnector(LogSink log)
    {
        private static readonly HostFilter Official = new(HostFilter.OfficialHosts, allowlist: true);

        private readonly object _lock = new();
        private readonly HashSet<string> _strictBlocked = [];
        private readonly HashSet<string> _seen = [];
        private readonly Dictionary<TcpClient, string> _open = [];
        private volatile IReadOnlyList<IpRange>? _strictRanges;

        /// <summary>
        /// While the strict firewall is on, the ranges the game may reach; null when it is off. The firewall only
        /// sees the game talking to the proxy on loopback, so the proxy has to apply the same limit itself or it
        /// would be a way around it. Hosts under the official domains are permitted by name, because their CDN
        /// addresses change. Setting this closes open connections that are no longer permitted.
        /// </summary>
        public IReadOnlyList<IpRange>? StrictRanges
        {
            get => _strictRanges;
            set
            {
                _strictRanges = value;
                if (value != null) CloseWhere((client, host) => !IsStrictAllowed(value, host, RemoteAddress(client)));
            }
        }

        /// <summary>Closes the open connections to hosts that are no longer permitted.</summary>
        public void CloseUnless(Func<string, bool> permitted) => CloseWhere((_, host) => !permitted(host));

        private void CloseWhere(Func<TcpClient, string, bool> match)
        {
            TcpClient[] drop;
            lock (_lock) drop = _open.Where(u => match(u.Key, u.Value)).Select(u => u.Key).ToArray();
            foreach (var client in drop) client.Dispose();
        }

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
        public async Task<TcpClient?> ConnectAsync(string host, int port, CancellationToken token)
        {
            bool isNew;
            lock (_lock) isNew = _seen.Add($"{host}:{port}");

            var upstream = new TcpClient();
            try
            {
                IPAddress[] addresses = await Dns.GetHostAddressesAsync(host.Trim('[', ']'), token);
                if (isNew) log.Network($"NET {host}:{port} -> {string.Join(", ", addresses.Take(4).Select(a => a.ToString()))}");
                if (_strictRanges is { } ranges)
                {
                    addresses = addresses.Where(a => IsStrictAllowed(ranges, host, a)).ToArray();
                    if (addresses.Length == 0)
                    {
                        lock (_lock) isNew = _strictBlocked.Add(host);
                        if (isNew) log.Network($"STRICT BLOCKED {host}:{port} (proxy)");
                        upstream.Dispose();
                        return null;
                    }
                }
                await upstream.ConnectAsync(addresses, port, token);
                upstream.NoDelay = true;
                lock (_lock) _open[upstream] = host;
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
                if (isNew) log.Network($"NET {host}:{port} could not be reached");
                Release(upstream);
                return null;
            }
        }

        /// <summary>Closes a connection made here.</summary>
        public void Release(TcpClient upstream)
        {
            lock (_lock) _open.Remove(upstream);
            upstream.Dispose();
        }
    }
}
