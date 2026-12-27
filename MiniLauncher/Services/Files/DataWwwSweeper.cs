using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Before the game launches, sweeps each player-data folder's <c>data\www</c> cache for files the game
    /// loads and <b>executes</b> from there at startup. The game's loadwwwcache looks in <c>data\www</c> for
    /// about 70 module names (config, container, res.Developer, res.policyAgeControl, ...) BEFORE its own originals,
    /// and runs a cached <c>.data</c>/<c>.data2</c> through loadstring. The game itself only ever saves
    /// <c>conn.data2</c> (a server address) there, so any other cache file is the persistence trick an in-game payload
    /// uses to re-run itself on every launch. Such a file is quarantined (moved out, kept for review); the game then
    /// falls back to the original inside its own package.
    ///
    /// <para>The China client is different: it downloads updated modules (res.Developer.data2 and others) into its own
    /// <c>data\www</c>. This launcher does not start that client, so there only the core startup names are taken.</para>
    ///
    /// <para>Limits (by design): this cleans up BEFORE a launch; it does NOT stop a payload written DURING play
    /// — that needs the in-game patch. The known-good set was observed on one machine, so matches are
    /// quarantined (reversible), never deleted.</para>
    /// </summary>
    public static class DataWwwSweeper
    {
        // The one cache file the game writes to data\www itself (every SaveWWWFile call uses the name "conn"). It is
        // downloaded and rewritten at each start.
        private const string OwnCacheFile = "conn.data2";

        // The China client's data folder, and the names still quarantined there: no update of its was seen to use them.
        private const string ChinaDataFolder = "miniworddata110";
        private static readonly HashSet<string> CoreModules = new(StringComparer.OrdinalIgnoreCase)
        {
            "json", "errorcode", "errorcodetostring", "config", "threadpool", "container",
        };

        // LoadWWWFile runs a file with one of these extensions, whatever module it is named after.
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
        /// <item>the <c>data\www</c> auto-run cache (any <c>.data</c>/<c>.data2</c> but the game's own, or any program/script);</item>
        /// <item>the loose unsandboxed loaders elsewhere (hotfix / Block_Cfg / debug.test / debug.cmd / <c>*.list</c>
        /// with injected code), using the SAME rules as the live watchdog.</item>
        /// </list>
        /// This closes the gap where such a loader was planted during an earlier session that ran OUTSIDE the
        /// launcher: the live FileSystemWatcher only sees files that appear while it is running, so a loader
        /// already on disk at launch would otherwise be loaded before anything noticed. For every match it calls
        /// <paramref name="quarantine"/> (move aside, return the new path or null) and returns the original paths
        /// quarantined.
        /// </summary>
        public static List<string> Sweep(IEnumerable<string> dataDirs, Func<string, string?> quarantine, LogSink log)
        {
            var quarantined = new List<string>();
            foreach (string dataDir in dataDirs)
            {
                if (string.IsNullOrEmpty(dataDir)) continue;

                // 1. data\www auto-run cache (our own name/extension rule).
                bool china = Path.GetFileName(Path.TrimEndingDirectorySeparator(dataDir))
                    .Equals(ChinaDataFolder, StringComparison.OrdinalIgnoreCase);
                SweepTree(Path.Combine(dataDir, "data", "www"), p => IsSuspicious(p, china), quarantine, log, quarantined);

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
            Func<string, string?> quarantine, LogSink log, List<string> quarantined)
        {
            if (!Directory.Exists(dir)) return;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories); }
            catch (Exception ex) { log.Warn($"(pre-launch sweep could not list {dir}: {ex.Message})"); return; }

            foreach (string file in files)
                if (isSuspicious(file))
                    Quarantine(file, quarantine, log, quarantined);
        }

        private static void Quarantine(string file, Func<string, string?> quarantine, LogSink log, List<string> quarantined)
        {
            log.Attack($"pre-launch sweep: suspicious file {file}");
            string? dest = quarantine(file);
            if (dest != null) quarantined.Add(file);
        }

        /// <summary>
        /// A file in <c>data\www</c> is suspicious if it is a program/script, or a cache file the game would run that
        /// is not the one it saves there itself (conn.data2). For the China client, only the core startup names count.
        /// </summary>
        public static bool IsSuspicious(string path, bool china = false)
        {
            string ext = Path.GetExtension(path);
            if (ProgramExtensions.Contains(ext)) return true;
            if (!ExecutedExtensions.Contains(ext)) return false;
            if (china) return CoreModules.Contains(Path.GetFileNameWithoutExtension(path));
            return !Path.GetFileName(path).Equals(OwnCacheFile, StringComparison.OrdinalIgnoreCase);
        }
    }
}
