using System.IO;
using Microsoft.Win32;

namespace MiniLauncher.Services
{
    /// <summary>What a persistence watch found.</summary>
    public sealed record PersistenceHit(string Target, string Reason, bool ForceClose, bool IsFile);

    /// <summary>
    /// Watches the two places outside the game folder where an attacker most often installs auto-run
    /// persistence while the game is open:
    /// <list type="bullet">
    /// <item>The user's Startup folder — a program or shortcut appearing there runs on every logon. A new
    /// executable/shortcut here is treated as a clear attack sign (force-close + quarantine).</item>
    /// <item>The HKCU Run / RunOnce registry keys — a new or changed value runs on logon. These keys are
    /// noisier (legitimate installers touch them), so a change is reported and warned about but does not
    /// force-close the game on its own.</item>
    /// </list>
    /// It deliberately does NOT watch all of %APPDATA%/%LOCALAPPDATA%/%TEMP%, which see constant legitimate
    /// writes and would drown the signal.
    /// </summary>
    public sealed class PersistenceWatchdog : IDisposable
    {
        private static readonly HashSet<string> RunApps = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".com", ".scr", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse",
            ".wsf", ".wsh", ".msi", ".msp", ".hta", ".cpl", ".jar", ".pif", ".lnk", ".url",
        };

        private static readonly (RegistryHive Hive, string Path)[] RunKeys =
        [
            (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run"),
            (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\RunOnce"),
        ];

        private readonly Action<PersistenceHit> _onHit;
        private readonly Action<string> _log;
        private readonly FileSystemWatcher? _startupWatcher;
        private readonly Dictionary<string, string> _runBaseline = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _reported = [];
        private readonly Thread _registryThread;
        private readonly ManualResetEventSlim _stop = new(false);
        private readonly object _lock = new();

        public PersistenceWatchdog(Action<PersistenceHit> onHit, Action<string> log)
        {
            _onHit = onHit;
            _log = log;

            try
            {
                string startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                if (Directory.Exists(startup))
                {
                    _startupWatcher = new FileSystemWatcher(startup)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime
                                     | NotifyFilters.Size | NotifyFilters.LastWrite,
                    };
                    _startupWatcher.Created += OnStartupChanged;
                    _startupWatcher.Renamed += OnStartupChanged;
                    _startupWatcher.Changed += OnStartupChanged;
                    _startupWatcher.EnableRaisingEvents = true;
                }
            }
            catch (Exception ex) { _log($"Startup-folder watch could not start: {ex.Message}"); }

            SnapshotRunKeys(_runBaseline);
            _registryThread = new Thread(WatchRegistry) { IsBackground = true, Name = "PersistenceWatchdog" };
            _registryThread.Start();
        }

        private void OnStartupChanged(object sender, FileSystemEventArgs e)
        {
            string ext = Path.GetExtension(e.Name ?? "");
            if (!RunApps.Contains(ext)) return;
            lock (_lock) { if (!_reported.Add("startup:" + e.FullPath)) return; }
            _onHit(new PersistenceHit(e.FullPath,
                $"a program was added to the Windows Startup folder: {e.FullPath}", ForceClose: true, IsFile: true));
        }

        // Poll the Run keys rather than use a registry change callback: two tiny keys every couple of seconds
        // is negligible and avoids the extra native plumbing.
        private void WatchRegistry()
        {
            while (!_stop.Wait(2000))
            {
                var current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                SnapshotRunKeys(current);
                foreach (var (key, value) in current)
                {
                    if (_runBaseline.TryGetValue(key, out string? old) && old == value) continue;
                    lock (_lock) { if (!_reported.Add("run:" + key + "=" + value)) continue; }
                    string verb = _runBaseline.ContainsKey(key) ? "changed" : "added";
                    _onHit(new PersistenceHit(key,
                        $"a logon auto-run entry was {verb} ({key} = {value})", ForceClose: false, IsFile: false));
                }
                _runBaseline.Clear();
                foreach (var kv in current) _runBaseline[kv.Key] = kv.Value;
            }
        }

        private void SnapshotRunKeys(Dictionary<string, string> into)
        {
            foreach (var (hive, path) in RunKeys)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                    using var key = baseKey.OpenSubKey(path);
                    if (key == null) continue;
                    foreach (string name in key.GetValueNames())
                        into[$"{hive}\\{path}\\{name}"] = key.GetValue(name)?.ToString() ?? "";
                }
                catch (Exception ex) { _log($"Could not read {hive}\\{path}: {ex.Message}"); }
            }
        }

        public void Dispose()
        {
            _stop.Set();
            _startupWatcher?.Dispose();
            try { _registryThread.Join(TimeSpan.FromSeconds(1)); } catch { }
            _stop.Dispose();
        }
    }
}
