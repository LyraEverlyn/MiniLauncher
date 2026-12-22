using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Watches the game folder for a newly created or renamed executable file. The game ships with its own
    /// executables and does not drop new ones at runtime, so a new .exe/.dll/.bat/.ps1/etc. appearing is a
    /// strong sign of an attack (it is what the observed payload does — write and run a program). On a match
    /// it calls back so the launcher can force-close the game.
    /// </summary>
    public sealed class FileDropWatchdog : IDisposable
    {
        private static readonly HashSet<string> DangerousExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".com", ".scr", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse",
            ".wsf", ".wsh", ".msi", ".msp", ".hta", ".cpl", ".jar", ".pif", ".reg", ".sys", ".drv",
        };

        private readonly FileSystemWatcher _watcher;
        private readonly Action<string> _onDrop;
        private readonly object _lock = new();
        private bool _fired;

        public FileDropWatchdog(string gameDir, Action<string> onDrop)
        {
            _onDrop = onDrop;
            _watcher = new FileSystemWatcher(gameDir)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime,
            };
            _watcher.Created += OnChanged;
            _watcher.Renamed += OnChanged;
            _watcher.EnableRaisingEvents = true;
        }

        private void OnChanged(object sender, FileSystemEventArgs e)
        {
            if (!DangerousExtensions.Contains(Path.GetExtension(e.Name ?? ""))) return;
            lock (_lock)
            {
                if (_fired) return;
                _fired = true;
            }
            _onDrop($"an executable was dropped into the game folder: {e.FullPath}");
        }

        public void Dispose()
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
        }
    }
}
