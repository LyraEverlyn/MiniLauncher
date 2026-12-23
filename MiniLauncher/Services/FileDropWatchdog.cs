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

        // The game writes an empty dev_hotfix.lua as part of normal operation, so it is only a signal with
        // content in it.
        private const string EmptyWhenBenign = "dev_hotfix.lua";

        private readonly List<FileSystemWatcher> _watchers = [];
        private readonly Action<string, string> _onDrop;
        private readonly object _lock = new();
        private bool _fired;

        /// <param name="onDrop">Called with (full path of the dropped file, human reason) on the first match.</param>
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

        private void OnChanged(object sender, FileSystemEventArgs e)
        {
            string name = Path.GetFileName(e.Name ?? "");
            string? reason = null;
            if (DangerousExtensions.Contains(Path.GetExtension(name)))
                reason = $"an executable was dropped into the game folder: {e.FullPath}";
            else if (InjectionFiles.Contains(name))
                reason = $"a code-injection file appeared in the game folder: {e.FullPath}";
            else if (name.Equals(EmptyWhenBenign, StringComparison.OrdinalIgnoreCase) && HasContent(e.FullPath))
                reason = $"the hotfix file was given content: {e.FullPath}";
            if (reason == null) return;

            lock (_lock)
            {
                if (_fired) return;
                _fired = true;
            }
            _onDrop(e.FullPath, reason);
        }

        private static bool HasContent(string path)
        {
            try { return new FileInfo(path).Length > 0; }
            catch { return false; } // gone or locked — treat as no content rather than fire a false alarm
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
