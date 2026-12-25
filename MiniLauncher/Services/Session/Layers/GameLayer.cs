namespace MiniLauncher.Services
{
    /// <summary>The game itself, running inside the guard.</summary>
    /// <param name="onEmergency">Handles an emergency from the moment the game runs (reason, manual).</param>
    public sealed class GameLayer(Action<string, bool> onEmergency) : ISessionLayer
    {
        /// <summary>
        /// Put the game at Windows' lowest trust level. If that ever stops the game running, set this to false to
        /// fall back to Medium.
        /// </summary>
        public const bool LowIntegrity = true;

        private GameGuard? _guard;

        public Task StartAsync(SessionContext context)
        {
            var o = context.Options;
            context.Log.Info($"Game started, strict={o.Strict}, netFilter={o.NetFilter}, killSwitch={o.KillSwitch}");
            // deElevate: the launcher runs as admin, but the game must NOT inherit that — start it with a
            // normal-user token so code that gets into the game cannot act as admin on the PC.
            _guard = context.Guard = GameGuard.Start(context.ExePath, context.Arguments, o.Strict, context.Log,
                killOnForeign: o.KillSwitch, deElevate: true, lowIntegrity: LowIntegrity,
                fenced: context.ReadFence);
            // Arm the emergency response (hotkey / tray / log-window button / watchdogs) before any watchdog starts.
            EmergencyController.Handler = onEmergency;
            return Task.CompletedTask;
        }

        public void Dispose() => _guard?.Dispose();
    }
}
