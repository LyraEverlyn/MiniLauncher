using System.IO;
using MiniLauncher.Services;

namespace MiniLauncher
{
    public static class Program
    {
        /// <summary>The game's install folder: %APPDATA%\miniworldOverseasgame.</summary>
        public static string GameDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "miniworldOverseasgame");

        [STAThread]
        public static int Main(string[] args)
        {
            // The elevated firewall helper is this same program, without a window.
            if (args.Length == 3 && args[0] == FirewallHelper.Argument && int.TryParse(args[2], out int launcherPid))
            {
                try { return FirewallHelper.Run(args[1], launcherPid); }
                catch (Exception ex) when (ex is System.IO.IOException or TimeoutException or FormatException) { return 4; }
            }

            // Headless maintenance commands (used on-device to set up / check the game-file baseline).
            if (args.Length >= 1 && (args[0] == "--make-manifest" || args[0] == "--verify-manifest"))
                return RunManifestCommand(args);

            var app = new App();
            app.InitializeComponent();
            return app.Run();
        }

        private static int RunManifestCommand(string[] args)
        {
            string gameDir = args.Length >= 2 ? args[1] : GameDir;
            if (args[0] == "--make-manifest")
            {
                string? outPath = args.Length >= 3 ? args[2] : null;
                int n = GameManifest.Generate(gameDir, outPath);
                Diagnostics.Log($"Manifest created: {n} files from {gameDir} -> {outPath ?? GameManifest.DefaultPath}");
                return 0;
            }

            var manifest = GameManifest.Load();
            if (manifest == null) { Diagnostics.Log("Verify: no manifest found"); return 2; }
            var report = GameManifest.Verify(gameDir, manifest);
            Diagnostics.Log($"Verify: checked={report.Checked}, modified={report.Modified.Count}, " +
                $"missing={report.Missing.Count}, unexpected={report.UnexpectedExecutables.Count}");
            foreach (string f in report.Modified) Diagnostics.Log("  MODIFIED " + f);
            foreach (string f in report.Missing) Diagnostics.Log("  MISSING " + f);
            foreach (string f in report.UnexpectedExecutables) Diagnostics.Log("  UNEXPECTED " + f);
            return report.Clean ? 0 : 1;
        }
    }
}
