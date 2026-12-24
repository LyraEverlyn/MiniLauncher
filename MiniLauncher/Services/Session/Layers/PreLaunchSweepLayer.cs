namespace MiniLauncher.Services
{
    /// <summary>
    /// Before the game process is created, sweeps its data\www cache for a file the game would load+run at startup
    /// (the persistence trick an in-game payload uses to re-run itself every launch). Any such file is quarantined
    /// so this launch cannot load it. Runs regardless of the switches because it is a cleanup, not an active kill.
    /// </summary>
    public sealed class PreLaunchSweepLayer : ISessionLayer
    {
        public Task StartAsync(SessionContext context)
        {
            context.DataDirs = GameInstall.DataFolders();
            var swept = DataWwwSweeper.Sweep(context.DataDirs, p => Quarantine.Isolate(p, context.Log), context.Log);
            context.SweptFiles = swept;
            if (swept.Count > 0)
                context.Log.Warn($"data\\www pre-launch sweep quarantined {swept.Count} suspicious file(s)");
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }
}
