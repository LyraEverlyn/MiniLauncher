namespace MiniLauncher.Services
{
    /// <summary>
    /// Opt-in "reduce" mode: refuses the team-invite / friend push channel. The push gateway address is fetched
    /// from a "/minilb/" endpoint (alloc + rpc), after which the game opens a RAW socket to the returned gateway.
    /// A live trace showed the alloc does NOT always use port 19601 — the gateway host:port is server-supplied and
    /// changed to 101.44.163.69:19701 — so matching the port alone misses it. Any request whose PATH is under
    /// "/minilb/" is therefore refused, on any host and port. The raw gateway socket itself (19701/19702) is plain
    /// TCP the proxy never sees; <see cref="InviteGatewayFirewall"/> blocks those ports as a backup.
    /// The channel is refused by choice, not because it is an attack, so the game keeps running. DEFAULT OFF.
    /// </summary>
    public sealed class InviteChannelRule : IConnectionRule
    {
        public volatile bool Enabled;

        // Kept as a secondary signal (belt-and-suspenders with the path match).
        public static readonly int[] Ports = { 19601 };
        public static readonly int[] RawGatewayPorts = { 19701, 19702 };

        // The push-channel allocation/RPC endpoints all sit under this path; matching it catches the channel
        // whatever host or port the server hands out.
        public static bool IsInvitePath(string? path) =>
            !string.IsNullOrEmpty(path) && (path.Contains("/minilb/", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/minigate/gate", StringComparison.OrdinalIgnoreCase)); // the push socket itself

        public Refusal? Check(ConnectionRequest request)
        {
            if (!Enabled) return null;
            bool pathMatches = request.Kind == RequestKind.PlainHttp && IsInvitePath(request.Path);
            bool refused = request.Kind switch
            {
                RequestKind.PlainHttp => pathMatches || Ports.Contains(request.Port),
                // HTTPS can't show the path, so fall back to the port. A tunnel to a raw gateway port is refused
                // too; the raw-socket case is caught by the firewall backup.
                RequestKind.Tunnel => Ports.Contains(request.Port) || RawGatewayPorts.Contains(request.Port),
                _ => false,
            };
            return refused ? Refuse(request.Host, request.Port, pathMatches ? request.Path : "") : null;
        }

        public static Refusal Refuse(string host, int port, string detail)
        {
            string where = $"{host}:{port}{detail}";
            return new(RefusalKind.InviteChannel, where,
                $"INVITE CHANNEL BLOCKED {where} (team-invite/friend push; game not closed)");
        }
    }
}
