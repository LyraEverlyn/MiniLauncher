namespace MiniLauncher.Services
{
    /// <summary>
    /// The file-drop, logon-persistence and dev-bridge watchdogs for one game session. They run in every mode.
    /// A dropped program or script is always quarantined; "Kill on attack" only decides what happens next:
    /// the emergency response that closes the game, or (rescue mode) a warning that leaves it open.
    /// </summary>
    public sealed class SessionWatchdogs : IDisposable
    {
        private readonly FileDropWatchdog _drop;
        private readonly PersistenceWatchdog _persistence;
        private readonly DevBridgeWatchdog _devBridge;

        /// <summary>Why the dev-bridge connection was cut, or null.</summary>
        public string? DevBridgeContact => _devBridge.ContactReason;

        /// <param name="onAttack">Called with the reason after a clear attack sign was quarantined.</param>
        public SessionWatchdogs(IReadOnlyCollection<string> watchDirs, Action<string> onAttack, Action<string> log)
        {
            log($"Watching for dropped files in: {string.Join(", ", watchDirs)}");
            _drop = new FileDropWatchdog(watchDirs, (path, reason) =>
            {
                Quarantine.Isolate(path, log);
                onAttack(reason);
            });

            // A new program in the Startup folder is a clear attack sign. A Run-key change is noisier (installers
            // make them too), so it is only logged.
            _persistence = new PersistenceWatchdog(hit =>
            {
                log($"PERSISTENCE: {hit.Reason}");
                if (hit.IsFile) Quarantine.Isolate(hit.Target, log);
                if (hit.ForceClose) onAttack(hit.Reason);
            }, log);

            // The hub (120.24.63.165) carries the dohttp/dostring remote-code channel. A retail client never
            // connects there. The connection is cut and logged, but the game is not closed for it.
            _devBridge = new DevBridgeWatchdog(log: log);
            log("Watching for dev-bridge hub connections (cut + warn, not close): " +
                string.Join(", ", DevBridgeWatchdog.DefaultHubIps));
        }

        /// <summary>
        /// What to do about an attack sign: close the game, or in rescue mode warn and leave it open.
        /// </summary>
        public static Action<string> Response(bool killSwitch, Action<string> close, Action<string> warn,
            Action<string> log) => reason =>
        {
            if (killSwitch)
            {
                close(reason);
                return;
            }
            log($"ATTACK SIGN (rescue mode, game left OPEN): {reason}");
            warn(reason);
        };

        public void Dispose()
        {
            _drop.Dispose();
            _persistence.Dispose();
            _devBridge.Dispose();
        }
    }
}
