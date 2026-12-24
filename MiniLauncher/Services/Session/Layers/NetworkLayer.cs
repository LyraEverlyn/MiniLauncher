namespace MiniLauncher.Services
{
    /// <summary>
    /// Starts the local filtering proxy and points the game's network at it. Done before the game process is created
    /// so the child inherits the proxy environment variables. Does nothing when the network filter is off.
    /// </summary>
    public sealed class NetworkLayer : ISessionLayer
    {
        private static readonly string[] ProxyVariables =
            ["http_proxy", "https_proxy", "all_proxy", "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY"];

        private GameProxy? _proxy;
        private InviteGatewayFirewall? _inviteFirewall;

        public Task StartAsync(SessionContext context)
        {
            if (!context.Options.NetFilter) return Task.CompletedTask;
            var log = context.Log;
            var evidence = new BlockedHostEvidence(log);
            var proxy = _proxy = new GameProxy(HostFilter.Default(), log,
                onBlocked: host =>
                {
                    // Save the requests leading up to the block BEFORE anything else, so we can see what delivered
                    // the payload (e.g. a /server/friend fetch right before a GitHub call) — this happens whether
                    // or not the game is closed.
                    evidence.Save(host, _proxy?.RecentRequests() ?? []);
                    context.Response.OnPayloadHost(host);
                },
                blockTelemetry: context.Options.BlockTelemetry);
            context.Proxy = proxy;

            // Apply the saved choices BEFORE the game starts, so they hold from the first connection (the tray can
            // only change them afterwards).
            proxy.BlockInviteChannel = LockdownSettings.InviteBlockOn;
            proxy.AllowFriendList = LockdownSettings.FriendListOn;
            proxy.OfficialOnly = LockdownSettings.OfficialOnlyOn;
            log.Network($"Official servers only: {(proxy.OfficialOnly ? "ON" : "OFF")}");
            if (proxy.BlockInviteChannel)
            {
                log.Network("Invite channel block ON (saved setting) — team-invite/friend push refused");
                // Backup to the proxy's /minilb/ path block: the game fetches the gateway over HTTP (proxy can
                // refuse) then opens a RAW socket to it (proxy can't see). Block those gateway ports at the WFP
                // layer for the game's exes. Independent of strict mode; a failure here never blocks launch. The
                // gateway port is server-supplied, so this is a backup — the proxy path match is the primary control.
                _inviteFirewall = InviteGatewayFirewall.TryStart(
                    GameInstall.FindExecutables(context.ExeDir), InviteGatewayFirewall.DefaultPorts, log);
            }

            string address = $"http://127.0.0.1:{proxy.Port}";
            foreach (string name in ProxyVariables) Environment.SetEnvironmentVariable(name, address);
            log.Network($"Network filter on, proxy {address}");
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            _proxy?.Dispose();
            _inviteFirewall?.Dispose();
        }
    }
}
