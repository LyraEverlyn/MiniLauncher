namespace MiniLauncher.Services
{
    /// <summary>
    /// Watches both the install folder (executables) and the per-account data folders (miniworddata410/999 — where
    /// the loose scripts the main VM reloads actually live), logon persistence and the dev-bridge hub.
    /// </summary>
    public sealed class WatchdogsLayer : ISessionLayer
    {
        private SessionWatchdogs? _watchdogs;

        public Task StartAsync(SessionContext context)
        {
            // The data folders are listed again: the game may have created one since the sweep.
            _watchdogs = context.Watchdogs = new SessionWatchdogs([context.ExeDir, .. GameInstall.DataFolders()],
                context.Response.OnAttackSign, context.Log);
            return Task.CompletedTask;
        }

        public void Dispose() => _watchdogs?.Dispose();
    }
}
