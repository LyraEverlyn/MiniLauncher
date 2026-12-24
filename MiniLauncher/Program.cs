using System.IO;
using MiniLauncher.Services;

namespace MiniLauncher
{
    public static class Program
    {
        /// <summary>The game's install folder: %APPDATA%\miniworldOverseasgame.</summary>
        public static string GameDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "miniworldOverseasgame");

        /// <summary>
        /// Every per-account player-data folder the game uses: %APPDATA%\miniworddata* (410, 999, 110, and ANY
        /// other id). Found by enumeration, not a fixed list, so a folder for an id we have not seen is watched
        /// and swept too. (Only folders the game actually loads at runtime, i.e. under %APPDATA%; a manual copy
        /// elsewhere such as F:\miniworddata410 is not loaded by the game, so it needs no live watching.)
        /// </summary>
        public static IReadOnlyList<string> GameDataFolders()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            try { return [.. Directory.EnumerateDirectories(appData, "miniworddata*")]; }
            catch { return []; }
        }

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

            // Single-instance: only one launcher window at a time. A second one would race the first (it would
            // re-label the game folders, false-warn that the game the first one started is "running outside the
            // launcher", and could start a second game). Held only for the GUI, not the headless/helper paths.
            using var singleInstance = new System.Threading.Mutex(initiallyOwned: true,
                @"Global\MiniLauncher_SingleInstance", out bool isOnlyInstance);
            if (!isOnlyInstance)
            {
                System.Windows.MessageBox.Show(
                    "MiniLauncher đang mở rồi. Hãy dùng cửa sổ đang chạy (nếu không thấy, kiểm tra khay hệ thống).",
                    "MiniLauncher", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
                return 0;
            }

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
