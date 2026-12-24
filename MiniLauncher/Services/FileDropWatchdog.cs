using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Watches the game folder for two things the game never does on its own, both strong signs of an attack:
    /// <list type="bullet">
    /// <item>A new executable file (.exe/.dll/.bat/.ps1/etc.) — what the observed payload does, write and run
    /// a program.</item>
    /// <item>One of the loose Lua/script files the game reloads from disk on a later launch without a sandbox
    /// (dev_hotfix.lua, ai_hotfix.lua, Block_Cfg.lua, debug.test, debug.cmd). These are the spots where an
    /// attacker can plant code that survives a restart. The game writes an empty dev_hotfix.lua itself, so
    /// that one only counts once it has content.</item>
    /// </list>
    /// On a match it calls back so the launcher can force-close the game and preserve the file for review.
    /// </summary>
    public sealed class FileDropWatchdog : IDisposable
    {
        private static readonly HashSet<string> DangerousExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".com", ".scr", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse",
            ".wsf", ".wsh", ".msi", ".msp", ".hta", ".cpl", ".jar", ".pif", ".reg", ".sys", ".drv",
        };

        // Loose code files the game reloads from disk, unsandboxed, on a later launch. Any of these appearing
        // is a code-injection signal.
        private static readonly HashSet<string> InjectionFiles = new(StringComparer.OrdinalIgnoreCase)
        {
            "ai_hotfix.lua", "Block_Cfg.lua", "debug.test", "debug.cmd",
        };

        // Hotfix files the game may pre-create empty as part of normal operation, so each is only a signal
        // once it has content. win_hotfix.txt is loaded by the main (unsandboxed) VM (hotfix.lua).
        private static readonly HashSet<string> EmptyWhenBenign = new(StringComparer.OrdinalIgnoreCase)
        {
            "dev_hotfix.lua", "win_hotfix.txt",
        };

        private readonly List<FileSystemWatcher> _watchers = [];
        private readonly Action<string, string> _onDrop;
        private readonly object _lock = new();
        private readonly HashSet<string> _handled = new(StringComparer.OrdinalIgnoreCase);

        /// <param name="onDrop">Called with (full path of the dropped file, human reason) once per matching file.</param>
        public FileDropWatchdog(string gameDir, Action<string, string> onDrop) : this([gameDir], onDrop) { }

        /// <summary>
        /// Watches several folders at once. The game keeps its executables in its install folder but its
        /// player data (where the loose hotfix/debug/config scripts the main VM reloads actually live) in a
        /// separate per-account folder, so both must be watched.
        /// </summary>
        public FileDropWatchdog(IEnumerable<string> dirs, Action<string, string> onDrop)
        {
            _onDrop = onDrop;
            foreach (string dir in dirs)
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                var watcher = new FileSystemWatcher(dir)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime
                                 | NotifyFilters.Size | NotifyFilters.LastWrite,
                };
                watcher.Created += OnChanged;
                watcher.Renamed += OnChanged;
                watcher.Changed += OnChanged;
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
        }

        /// <summary>
        /// Classifies a file that already exists (as opposed to one appearing live). Returns a human reason if it
        /// is one of the attack signals this watchdog reacts to, or null if it looks legitimate. Shared with the
        /// pre-launch sweep (DataWwwSweeper) so a loader planted during an earlier UNPROTECTED session — which
        /// the live FileSystemWatcher never saw because it was already on disk at launch — is caught too, by the
        /// exact same rules.
        /// </summary>
        public static string? ClassifyExisting(string path)
        {
            string name = Path.GetFileName(path);
            if (DangerousExtensions.Contains(Path.GetExtension(name)))
                return $"an executable in the game data: {path}";
            if (InjectionFiles.Contains(name))
                return $"a code-injection loader file: {path}";
            if (EmptyWhenBenign.Contains(name) && HasContent(path))
                return $"a hotfix file with content: {path}";
            if (Path.GetExtension(name).Equals(".list", StringComparison.OrdinalIgnoreCase)
                && ContainsExecutableLua(path))
                return $"a .list config file that contains executable code: {path}";
            return null;
        }

        private void OnChanged(object sender, FileSystemEventArgs e)
        {
            string name = Path.GetFileName(e.Name ?? "");
            string? reason = null;
            if (DangerousExtensions.Contains(Path.GetExtension(name)))
                reason = $"an executable was dropped into the game folder: {e.FullPath}";
            else if (InjectionFiles.Contains(name))
                reason = $"a code-injection file appeared in the game folder: {e.FullPath}";
            else if (EmptyWhenBenign.Contains(name) && HasContent(e.FullPath))
                reason = $"a hotfix file was given content: {e.FullPath}";
            // A .list config is loaded unsandboxed (safe_string2table -> loadstring), so a legit one is a pure
            // data table. These files are plaintext on disk, so scan their content: executable-Lua tokens that
            // never appear in a legit .list (validated on-device) mean code was injected into it.
            else if (Path.GetExtension(name).Equals(".list", StringComparison.OrdinalIgnoreCase)
                     && ContainsExecutableLua(e.FullPath))
                reason = $"a .list config file contains executable code: {e.FullPath}";
            if (reason == null) return;

            // Handle every distinct file once: a burst of dropped files all get quarantined, not just the
            // first. The same file raises several events (Created/Changed/Renamed); only act on it once.
            lock (_lock)
            {
                if (!_handled.Add(e.FullPath)) return;
            }
            _onDrop(e.FullPath, reason);
        }

        private static bool HasContent(string path)
        {
            try { return new FileInfo(path).Length > 0; }
            catch { return false; } // gone or locked — treat as no content rather than fire a false alarm
        }

        // Specific executable-Lua forms. Validated on-device against all legit .list files (0 false positives).
        // Deliberately NOT the bare "os." / "io." — those appear inside data strings (e.g. word-filter lists).
        private static readonly string[] ExecutableLuaTokens =
        [
            "loadstring", "loadfile", "dofile", "dostring", "dohttp", "require(",
            "ServiceAtClientSide", "package.loadlib", "function(",
            "os.execute", "io.popen", "io.open", "ShellExecute", "CreateProcess",
        ];

        private static bool ContainsExecutableLua(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                // .list configs are small; cap the read so a huge or padded file cannot stall the watcher.
                char[] buffer = new char[512 * 1024];
                int read = reader.Read(buffer, 0, buffer.Length);
                string text = new string(buffer, 0, read);
                foreach (string token in ExecutableLuaTokens)
                    if (text.Contains(token, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        public void Dispose()
        {
            foreach (var watcher in _watchers)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
        }
    }
}
