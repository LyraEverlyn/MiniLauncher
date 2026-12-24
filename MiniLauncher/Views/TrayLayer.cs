using MiniLauncher.Services;

namespace MiniLauncher.Views
{
    /// <summary>
    /// Shows the tray icon while the game runs. The strict firewall is off until the player turns it on from there.
    /// </summary>
    internal sealed class TrayLayer(Action openLog) : ISessionLayer
    {
        public FirewallTray? Tray { get; private set; }

        public Task StartAsync(SessionContext context)
        {
            Tray = new FirewallTray(GameInstall.FindExecutables(context.ExeDir), context.Proxy, context.Log, openLog);
            return Task.CompletedTask;
        }

        public void Dispose() => Tray?.Dispose();
    }
}
