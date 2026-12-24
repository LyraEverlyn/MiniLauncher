namespace MiniLauncher.Services
{
    /// <summary>
    /// A small Windows Filtering Platform firewall that blocks the game's own executables from reaching a fixed
    /// set of REMOTE TCP ports — the team-invite / friend push gateway (19701/19702) and its allocator (19601).
    /// Nothing else on the machine is affected, and no other port of the game is touched.
    ///
    /// This is the backup to <see cref="GameProxy"/>'s "/minilb/" path block: the game fetches the gateway
    /// address over HTTP (which the proxy can refuse) and then opens a RAW socket straight to that gateway, which
    /// the proxy never sees. This catches that raw socket by port. It is independent of the strict firewall: it
    /// adds ONLY block filters (no permit), in its own dynamic session and sublayer, so it never interacts with
    /// the strict/emergency firewall and never opens anything up.
    /// </summary>
    /// <remarks>
    /// The session is dynamic, so Windows deletes every filter when this process exits or is killed — the port
    /// can never be left blocked after the launcher is gone. The launcher runs elevated, so this can run
    /// in-process (like the emergency firewall) with no helper. The gateway host:port is server-supplied and can
    /// change, so this is a backup, not the primary control; the proxy path match is the main defence.
    /// </remarks>
    public sealed class InviteGatewayFirewall : IDisposable
    {
        private readonly WfpSession _session;

        /// <summary>Ports blocked by default when the invite channel is being refused.</summary>
        public static readonly int[] DefaultPorts = { 19601, 19701, 19702 };

        /// <summary>
        /// Start the port block, or return null (with a logged reason) if it cannot be set up — the launcher's
        /// other defences still apply, so a failure here must never stop the game from launching.
        /// </summary>
        public static InviteGatewayFirewall? TryStart(IReadOnlyCollection<string> executables,
            IReadOnlyCollection<int> ports, LogSink log)
        {
            try
            {
                var fw = new InviteGatewayFirewall(executables, ports);
                log.Network($"Invite-gateway port block ON (WFP): refusing game TCP to ports {string.Join(", ", ports)}");
                return fw;
            }
            catch (Exception ex)
            {
                log.Warn($"Invite-gateway port block could NOT be set up ({ex.Message}) — relying on the proxy path block");
                return null;
            }
        }

        private InviteGatewayFirewall(IReadOnlyCollection<string> executables, IReadOnlyCollection<int> ports)
        {
            // Without a port condition the filter would cut the game off entirely.
            if (ports.Count == 0) throw new ArgumentException("No ports to block.", nameof(ports));
            _session = new WfpSession(executables, "MiniLauncher invite-gateway block", session =>
            {
                foreach (Guid layer in new[] { WfpSession.LayerConnectV4, WfpSession.LayerConnectV6 })
                    session.AddFilter(layer, "MiniLauncher: block invite gateway port", permit: false, ports: ports);
            });
        }

        public void Dispose() => _session.Dispose();
    }
}
