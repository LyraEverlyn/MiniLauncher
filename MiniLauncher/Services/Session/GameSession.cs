namespace MiniLauncher.Services
{
    /// <summary>
    /// Runs the game once, start to finish: starts every layer in order, waits for the game to exit, reports, and
    /// takes the layers down in reverse. If a layer fails to start, the ones after it never start, so the game never
    /// runs without the protections that come before it.
    /// </summary>
    public sealed class GameSession(IReadOnlyList<ISessionLayer> layers)
    {
        /// <summary>
        /// The layers of a real session, in starting order. Everything above <see cref="GameLayer"/> has to be in
        /// place before the game's first instruction; everything below it needs the running game.
        /// </summary>
        /// <param name="tray">The tray icon, which belongs to the user interface.</param>
        public static IReadOnlyList<ISessionLayer> StandardLayers(ISessionLayer tray)
        {
            var emergency = new EmergencyLayer(); // first, so its network cut is the last thing to be lifted
            return
            [
                emergency,
                new PreLaunchSweepLayer(),
                new NetworkLayer(),
                new FolderIntegrityLayer(),
                new ReadFenceLayer(),
                new GameLayer(emergency.Trigger),
                new LoadGuardLayer(),
                new SpawnWatchLayer(),
                new WatchdogsLayer(),
                tray,
            ];
        }

        /// <summary>Call on the UI thread; the layers and the view are called back on it.</summary>
        public async Task RunAsync(SessionContext context)
        {
            var started = new Stack<ISessionLayer>();
            try
            {
                foreach (var layer in layers)
                {
                    started.Push(layer); // before starting it, so a layer that fails half way is cleaned up too
                    await layer.StartAsync(context);
                }

                context.View.OnGameStarted();
                if (context.Guard is not { } guard) return;
                var blocked = await guard.Completion;

                var blockedHosts = context.Proxy?.BlockedHosts ?? [];
                context.Log.Info($"Game exited, kill={guard.KillReason ?? "(none)"}, {blocked.Count} programs blocked, " +
                    $"{blockedHosts.Count} hosts blocked, proxy saw {context.Proxy?.ConnectionCount ?? 0} connections");
                context.View.OnGameExited(new SessionResult(guard.KillReason, blocked, context.Proxy?.UnexpectedHosts ?? [],
                    context.Watchdogs?.DevBridgeContact, context.SweptFiles));
            }
            finally
            {
                EmergencyController.Handler = null; // nothing may trigger an emergency while the layers go down
                while (started.TryPop(out var layer)) layer.Dispose();
            }
        }
    }
}
