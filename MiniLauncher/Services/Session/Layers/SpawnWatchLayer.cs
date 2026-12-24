namespace MiniLauncher.Services
{
    /// <summary>
    /// Catches processes spawned through WMI/COM/scheduled task, which are NOT children of the game and so slip past
    /// the job object entirely. A clear spawn is always killed; what follows is the same as for the other watchdogs
    /// (close the game, or warn in rescue mode).
    /// </summary>
    public sealed class SpawnWatchLayer : ISessionLayer
    {
        private WmiSpawnWatchdog? _watchdog;

        public Task StartAsync(SessionContext context)
        {
            _watchdog = new WmiSpawnWatchdog([Environment.ProcessId, context.Guard!.GamePid],
                killOnDetect: true, onAttack: context.Response.OnAttackSign, context.Log);
            return Task.CompletedTask;
        }

        public void Dispose() => _watchdog?.Dispose();
    }
}
