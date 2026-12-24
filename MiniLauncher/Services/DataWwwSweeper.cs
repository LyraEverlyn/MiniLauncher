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

        /// <summary>
        /// Sweeps the <c>data\www</c> cache under each of <paramref name="dataDirs"/>. For every suspicious
        /// file it calls <paramref name="quarantine"/> (which should move the file aside and return its new
        /// path, or null if it could not). Returns the original paths that were quarantined.
        /// </summary>
        public static List<string> Sweep(IEnumerable<string> dataDirs, Func<string, string?> quarantine, Action<string> log)
        {
            var quarantined = new List<string>();
            foreach (string dataDir in dataDirs)
            {
                if (string.IsNullOrEmpty(dataDir)) continue;
                string wwwDir = Path.Combine(dataDir, "data", "www");
                if (!Directory.Exists(wwwDir)) continue;

                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(wwwDir, "*", SearchOption.AllDirectories); }
                catch (Exception ex) { log($"(data\\www sweep could not list {wwwDir}: {ex.Message})"); continue; }

                foreach (string file in files)
                {
                    if (!IsSuspicious(file)) continue;
                    log($"data\\www sweep: suspicious cache file {file}");
                    string? dest = quarantine(file);
                    if (dest != null) quarantined.Add(file);
                }
            }
            return quarantined;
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
