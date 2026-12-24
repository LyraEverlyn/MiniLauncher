using System.Diagnostics;
using System.IO;
using System.Management;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Catches the one process-spawn vector the job object (GameGuard) cannot: a payload that creates a process
    /// through WMI (Win32_Process.Create), COM (a surrogate in dllhost) or a scheduled task, instead of starting
    /// it as its own child. Those processes are children of WmiPrvSE/svchost/taskeng/dllhost, not of the game, so
    /// the job never sees them and the kernel child-process block (Strict guard) never applies.
    ///
    /// While the game is running, this subscribes to the system process-start trace and flags a process that is
    /// BOTH a known shell/LOLBin (cmd, powershell, wscript, rundll32, regsvr32, …) AND parented by one of those
    /// spawn-proxy hosts. That pairing is the escape signature; a shell the user starts from Explorer/Terminal has
    /// a normal parent and is ignored. On a flag it always logs+warns; when kill-on-detect is on (kill-switch) it
    /// also kills the spawned process and force-closes the game.
    ///
    /// Requires administrator to subscribe to the trace; the launcher already runs elevated. If the subscription
    /// cannot start, it logs once and stays inert — it never blocks launch.
    /// </summary>
    public sealed class WmiSpawnWatchdog : IDisposable
    {
        // Shell interpreters and living-off-the-land binaries a payload uses to run its next stage. A process
        // with one of these names, spawned by a WMI/COM/task host while the game runs, is the attack signature.
        private static readonly HashSet<string> SuspiciousImages = new(StringComparer.OrdinalIgnoreCase)
        {
            "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe", "mshta.exe",
            "rundll32.exe", "regsvr32.exe", "regasm.exe", "regsvcs.exe", "installutil.exe",
            "certutil.exe", "bitsadmin.exe", "cmstp.exe", "msbuild.exe", "hh.exe", "wmic.exe",
            "conhost.exe", "schtasks.exe", "curl.exe", "bitsadmin.exe",
        };

        // Parents that mean the process was started indirectly (WMI / COM), not as a child of whoever asked for
        // it — the specific escape a payload uses to step outside the game's job object. A shell/LOLBin spawned
        // by one of these while the game runs is treated as an attack and (in kill mode) force-closes the game.
        private static readonly HashSet<string> AutoKillParents = new(StringComparer.OrdinalIgnoreCase)
        {
            "wmiprvse.exe", "dllhost.exe",
        };

        // Parents that ALSO run legitimate background work: svchost hosts the Task Scheduler, so an ordinary
        // scheduled task firing while Everlyn plays would otherwise be killed (and close the game + raise the
        // theft alert). For these, a match is LOGGED as noteworthy but never auto-kills on its own.
        private static readonly HashSet<string> LogOnlyParents = new(StringComparer.OrdinalIgnoreCase)
        {
            "svchost.exe", "taskeng.exe", "schtasks.exe", "wmic.exe",
        };

        private readonly HashSet<int> _protectedPids;
        private readonly bool _killOnDetect;
        private readonly Action<string>? _onAttack;
        private readonly LogSink _log;
        private ManagementEventWatcher? _watcher;
        private bool _disposed;

        /// <param name="protectedPids">PIDs that must never be acted on (the launcher and the game).</param>
        /// <param name="killOnDetect">When true, kill the spawned process and invoke onAttack; otherwise log+warn only.</param>
        /// <param name="onAttack">Called with the reason when an attack is detected and killOnDetect is true (e.g. force-close the game).</param>
        public WmiSpawnWatchdog(IEnumerable<int> protectedPids, bool killOnDetect, Action<string>? onAttack, LogSink log)
        {
            _protectedPids = [.. protectedPids];
            _killOnDetect = killOnDetect;
            _onAttack = onAttack;
            _log = log;
            Start();
        }

        private void Start()
        {
            try
            {
                // Win32_ProcessStartTrace fires once per process creation with ProcessID/ParentProcessID/ProcessName.
                var query = new WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace");
                _watcher = new ManagementEventWatcher(query);
                _watcher.EventArrived += OnProcessStarted;
                _watcher.Start();
                _log.Info("WMI spawn watchdog on (catches WMI/COM/scheduled-task process spawns that escape the job)");
            }
            catch (Exception ex)
            {
                _log.Warn($"WMI spawn watchdog could not start (continuing without it): {ex.Message}");
                _watcher = null;
            }
        }

        private void OnProcessStarted(object sender, EventArrivedEventArgs e)
        {
            if (_disposed) return;
            try
            {
                string name = e.NewEvent["ProcessName"]?.ToString() ?? "";
                int pid = Convert.ToInt32(e.NewEvent["ProcessID"]);
                int parentPid = Convert.ToInt32(e.NewEvent["ParentProcessID"]);

                if (_protectedPids.Contains(pid) || _protectedPids.Contains(parentPid)) return;
                if (!SuspiciousImages.Contains(name)) return;

                string parentName = ParentImageName(parentPid);
                bool autoKill = AutoKillParents.Contains(parentName);
                bool logOnly = LogOnlyParents.Contains(parentName);
                if (!autoKill && !logOnly) return;

                string reason = $"{name} (pid {pid}) was spawned indirectly by {parentName} (pid {parentPid}) " +
                                "while the game is running — WMI/COM/scheduled-task spawn, escapes the job object";

                if (autoKill && _killOnDetect)
                {
                    _log.Attack($"WMI-SPAWN: {reason}");
                    TryKill(pid, name);
                    _onAttack?.Invoke(reason);
                }
                else
                {
                    // A background-service parent (e.g. a scheduled task via svchost) is too common to auto-close
                    // the game on; note it so it shows in the log/evidence, but take no action.
                    _log.Info($"WMI-SPAWN (note, not acted on — {parentName} also runs legitimate tasks): {reason}");
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"WMI spawn watchdog event error: {ex.Message}");
            }
        }

        private static string ParentImageName(int parentPid)
        {
            try { return Path.GetFileName(Process.GetProcessById(parentPid).ProcessName) + ".exe"; }
            catch { return ""; } // parent already exited, or no access
        }

        private void TryKill(int pid, string name)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.Kill(entireProcessTree: true);
                _log.Attack($"WMI-SPAWN: killed {name} (pid {pid})");
            }
            catch (Exception ex)
            {
                _log.Attack($"WMI-SPAWN: could not kill {name} (pid {pid}): {ex.Message}");
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_watcher != null)
                {
                    _watcher.EventArrived -= OnProcessStarted;
                    _watcher.Stop();
                    _watcher.Dispose();
                }
            }
            catch { /* ignore teardown errors */ }
        }
    }
}
