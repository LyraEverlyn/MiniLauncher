using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// The emergency response for one session: snapshot evidence, cut the game's network, close the game, quarantine
    /// auto-run files, then show the result. <see cref="EmergencyMode"/> decides the order; this supplies the real
    /// collectors and actions. The network stays cut until the session ends.
    /// </summary>
    public sealed class EmergencyLayer : ISessionLayer
    {
        private SessionContext? _context;
        private GameFirewall? _firewall;

        public Task StartAsync(SessionContext context)
        {
            _context = context;
            return Task.CompletedTask;
        }

        /// <summary>
        /// Runs synchronously, one at a time (held by <see cref="EmergencyController"/>'s latch). Safe to call from
        /// the hotkey, the tray, the log window or a watchdog.
        /// </summary>
        public void Trigger(string reason, bool manual)
        {
            if (_context is not { } context) return;
            var log = context.Log;
            string evidenceDir = "";
            var gamePids = new List<int>();
            if (context.Guard is { GamePid: > 0 } guard) gamePids.Add(guard.GamePid);

            EmergencyReport report = EmergencyMode.Trigger(reason, new EmergencyMode.Deps
            {
                RecentLog = () => SystemSnapshot.TailLines(Diagnostics.GuardLogPath, 200),
                Processes = SystemSnapshot.RunningProcesses,
                Connections = () => SystemSnapshot.TcpConnections(gamePids),
                ChangedFiles = () => SystemSnapshot.ChangedFilesSince(
                    WatchedRoots(context.ExeDir, context.DataDirs), context.StartedUtc),
                MakeEvidenceDir = () =>
                {
                    evidenceDir = Path.Combine(AppPaths.InData("emergency"), DateTime.Now.ToString("yyyyMMdd_HHmmss"));
                    Directory.CreateDirectory(evidenceDir);
                    return evidenceDir;
                },
                WriteEvidenceFile = (name, content) =>
                {
                    if (evidenceDir.Length > 0) File.WriteAllText(Path.Combine(evidenceDir, name), content);
                },
                CutNetwork = () =>
                {
                    string[] exes = GameInstall.FindExecutables(context.ExeDir);
                    if (exes.Length > 0) _firewall = new GameFirewall(exes, [], log, blockAll: true);
                },
                CloseGame = () => context.Guard?.KillAll(reason),
                QuarantineAutoRun = () => DataWwwSweeper.Sweep(context.DataDirs, p => Quarantine.Isolate(p, log), log),
                Log = log,
            });
            context.View.PresentEmergency(report, manual);
        }

        // The bounded set of locations worth checking for "files changed this session": the install folder and,
        // under each player-data folder, the loader subtrees + the folder root (not the huge per-map folders).
        private static List<(string, bool)> WatchedRoots(string exeDir, IReadOnlyList<string> dataDirs)
        {
            var roots = new List<(string, bool)> { (exeDir, true) };
            foreach (string d in dataDirs)
            {
                roots.Add((d, false)); // top level only (debug.test/cmd, win_hotfix)
                roots.Add((Path.Combine(d, "data", "www"), true));
                roots.Add((Path.Combine(d, "data", "http", "ma"), true));
                roots.Add((Path.Combine(d, "data", "http", "photo"), true));
                roots.Add((Path.Combine(d, "data", "temp", "block_test_cfg"), true));
            }
            return roots;
        }

        public void Dispose() => _firewall?.Dispose();
    }
}
