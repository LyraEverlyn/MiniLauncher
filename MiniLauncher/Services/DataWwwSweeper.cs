using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Before the game launches, sweeps each player-data folder's <c>data\www</c> cache for files the game
    /// loads and <b>executes</b> from there at startup. The game's init.lua reads a fixed set of names
    /// (json / errorcode / errorcodetostring / config / threadpool / container) out of <c>data\www</c>
    /// BEFORE its own originals, and LoadWWWFile runs a cached <c>.data</c>/<c>.data2</c> through loadstring.
    /// A legitimate install only caches <c>conn.data2</c> (a server address) there, so one of those executable
    /// loader names — or any program/script file — appearing in <c>data\www</c> is the persistence trick an
    /// in-game payload uses to re-run itself on every launch (the behaviour the "first Mini World virus" chatter
    /// described). Such a file is quarantined (moved out, kept for review) so the next launch cannot load it.
    ///
    /// <para>Limits (by design): this cleans up BEFORE a launch; it does NOT stop a payload written DURING play
    /// — that needs the in-game patch. The known-good set was observed on one machine, so matches are
    /// quarantined (reversible), never deleted.</para>
    /// </summary>
    public static class DataWwwSweeper
    {
        // Names the game loads and runs from data\www at startup, before its own originals (init.lua:164-169).
        // A file with one of these stems and a .data/.data2 extension in data\www is the auto-run persistence slot.
        private static readonly HashSet<string> ExecutedStems = new(StringComparer.OrdinalIgnoreCase)
        {
            "json", "errorcode", "errorcodetostring", "config", "threadpool", "container",
        };

        private static readonly HashSet<string> ExecutedExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".data", ".data2",
        };

        // Program/script files never belong in the www cache at all.
        private static readonly HashSet<string> ProgramExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".com", ".scr", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse",
            ".wsf", ".wsh", ".msi", ".msp", ".hta", ".cpl", ".jar", ".pif", ".reg", ".sys", ".drv", ".lua",
        };

        // Subtrees under a player-data folder that hold files the main (unsandboxed) VM loads+runs at startup.
        // Each is small relative to the whole data folder, so scanning them at launch stays cheap — the large
        // per-map w&lt;id&gt; folders are deliberately NOT walked.
        private static readonly string[] LoaderSubtrees =
        [
            Path.Combine("data", "http", "ma"),          // dev_hotfix.lua / ai_hotfix.lua and other hotfix loaders
            Path.Combine("data", "http", "photo"),       // *.list config (plaintext, content-scanned)
            Path.Combine("data", "temp", "block_test_cfg"), // Block_Cfg.lua
        ];

        /// <summary>
        /// Before launch, sweeps each player-data folder in <paramref name="dataDirs"/> for a file the game would
        /// load and run at startup. Two kinds:
        /// <list type="bullet">
        /// <item>the <c>data\www</c> auto-run cache (loader-name <c>.data</c>/<c>.data2</c> or any program/script);</item>
        /// <item>the loose unsandboxed loaders elsewhere (hotfix / Block_Cfg / debug.test / debug.cmd / <c>*.list</c>
        /// with injected code), using the SAME rules as the live watchdog.</item>
        /// </list>
        /// This closes the gap where such a loader was planted during an earlier session that ran OUTSIDE the
        /// launcher: the live FileSystemWatcher only sees files that appear while it is running, so a loader
        /// already on disk at launch would otherwise be loaded before anything noticed. For every match it calls
        /// <paramref name="quarantine"/> (move aside, return the new path or null) and returns the original paths
        /// quarantined.
        /// </summary>
        public static List<string> Sweep(IEnumerable<string> dataDirs, Func<string, string?> quarantine, Action<string> log)
        {
            var quarantined = new List<string>();
            foreach (string dataDir in dataDirs)
            {
                if (string.IsNullOrEmpty(dataDir)) continue;

                // 1. data\www auto-run cache (our own stem/extension rule).
                SweepTree(Path.Combine(dataDir, "data", "www"), IsSuspicious, quarantine, log, quarantined);

                // 2. the loose main-VM loader subtrees (shared watchdog rules).
                foreach (string rel in LoaderSubtrees)
                    SweepTree(Path.Combine(dataDir, rel),
                              p => FileDropWatchdog.ClassifyExisting(p) != null, quarantine, log, quarantined);

                // 3. the data-folder root itself (top level only) for debug.test / debug.cmd / win_hotfix.txt.
                try
                {
                    foreach (string file in Directory.EnumerateFiles(dataDir, "*", SearchOption.TopDirectoryOnly))
                        if (FileDropWatchdog.ClassifyExisting(file) != null)
                            Quarantine(file, quarantine, log, quarantined);
                }
                catch { /* a missing/locked root is not fatal */ }
            }
            return quarantined;
        }

        private static void SweepTree(string dir, Func<string, bool> isSuspicious,
            Func<string, string?> quarantine, Action<string> log, List<string> quarantined)
        {
            if (!Directory.Exists(dir)) return;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories); }
            catch (Exception ex) { log($"(pre-launch sweep could not list {dir}: {ex.Message})"); return; }

            foreach (string file in files)
                if (isSuspicious(file))
                    Quarantine(file, quarantine, log, quarantined);
        }

        private static void Quarantine(string file, Func<string, string?> quarantine, Action<string> log, List<string> quarantined)
        {
            log($"pre-launch sweep: suspicious file {file}");
            string? dest = quarantine(file);
            if (dest != null) quarantined.Add(file);
        }

        /// <summary>
        /// A file in <c>data\www</c> is suspicious if it is a program/script, or it uses one of the auto-executed
        /// loader names the game runs from here at startup. The game's own legit cache (conn.data2) is neither,
        /// so it is left alone.
        /// </summary>
        public static bool IsSuspicious(string path)
        {
            string ext = Path.GetExtension(path);
            if (ProgramExtensions.Contains(ext)) return true;
            if (ExecutedExtensions.Contains(ext)
                && ExecutedStems.Contains(Path.GetFileNameWithoutExtension(path)))
                return true;
            return false;
        }
    }
}
