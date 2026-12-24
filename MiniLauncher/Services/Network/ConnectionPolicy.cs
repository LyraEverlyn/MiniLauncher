namespace MiniLauncher.Services
{
    /// <summary>
    /// Decides what the game may connect to: asks each rule in turn, and the first refusal wins. The order matters.
    /// Telemetry and invites are refused quietly, so they are asked before the host rules, where a refusal can mean
    /// an attack and close the game. To add a rule, put it in the right place in the list.
    /// </summary>
    public sealed class ConnectionPolicy
    {
        private readonly IConnectionRule[] _all;
        private readonly IConnectionRule[] _hostRules;

        public TelemetryRule Telemetry { get; } = new();
        public InviteChannelRule Invites { get; } = new();
        public OfficialOnlyRule OfficialOnly { get; } = new();

        /// <param name="filter">The hosts that count as payload hosts.</param>
        public ConnectionPolicy(HostFilter filter)
        {
            // A payload host is judged before the official list, so it stays refused even if the player allowed it.
            _hostRules = [new PayloadHostRule(filter), OfficialOnly];
            _all = [Telemetry, Invites, .. _hostRules];
        }

        /// <summary>The first rule's refusal, or null when the connection is allowed.</summary>
        public Refusal? Check(ConnectionRequest request) => FirstRefusal(_all, request);

        /// <summary>Like <see cref="Check"/>, but asks only the rules about which hosts are permitted.</summary>
        public Refusal? CheckHost(ConnectionRequest request) => FirstRefusal(_hostRules, request);

        /// <summary>Whether a connection that is already open to this host may stay open.</summary>
        public bool PermitsHost(string host) => CheckHost(new(RequestKind.Tunnel, host, 0, "", host)) == null;

        private static Refusal? FirstRefusal(IConnectionRule[] rules, ConnectionRequest request)
        {
            foreach (var rule in rules)
                if (rule.Check(request) is { } refusal) return refusal;
            return null;
        }
    }
}
