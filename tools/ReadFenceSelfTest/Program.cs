using MiniLauncher.Models;
using MiniLauncher.Services;

namespace MiniLauncher.ReadFenceSelfTest;

/// <summary>
/// Raises the read fence on this PC's real folders without starting the game, prints what Windows refused, and takes it
/// down again. Run it as administrator, like the launcher, with the game closed. Exit code 0: everything was refused.
/// </summary>
internal static class Program
{
    private static async Task<int> Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (GameInstall.RunningProcessNames().Count > 0)
        {
            Console.WriteLine("Close the game first.");
            return 2;
        }
        bool saved = LockdownSettings.ReadFenceOn;
        LockdownSettings.ReadFenceOn = true;
        try
        {
            var view = new View();
            var context = new SessionContext(Path.Combine(GameInstall.Dir, GameLaunch.Executable), "",
                new LaunchOptions(true, true, true, true), view, (kind, text) => Console.WriteLine($"[{kind}] {text}"))
            { DataDirs = GameInstall.DataFolders() };
            using (var layer = new ReadFenceLayer()) await layer.StartAsync(context);

            var folders = PrivateFolders.OfThisPc([]);
            int left = folders.Personal().Concat(folders.Elsewhere()).Concat(folders.Landmarks()).Count(HasEntry);
            Console.WriteLine($"fence up: {context.ReadFence}, warnings: {view.Warnings}, entries left afterwards: {left}");
            return context.ReadFence && view.Warnings == 0 && left == 0 ? 0 : 1;
        }
        finally { LockdownSettings.ReadFenceOn = saved; }
    }

    private static bool HasEntry(string path)
    {
        try { return GameReadFence.HasEntry(path); }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private sealed class View : ISessionView
    {
        public int Warnings { get; private set; }
        public void ShowLaunchStatus(string? status) { }
        public void OnGameStarted() { }
        public void OnGameExited(SessionResult result) { }
        public void Warn(string text) { Warnings++; Console.WriteLine("WARNING " + text); }
        public void PresentEmergency(EmergencyReport report, bool manual) { }
    }
}
