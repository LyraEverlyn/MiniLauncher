using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Runs the game inside a job object and terminates every process it starts that is not one of
    /// the game's own executables. The launcher has to stay alive while the game runs; if it dies,
    /// Windows closes the job and the game with it, so the game never keeps running unguarded.
    /// </summary>
    /// <remarks>
    /// In the default mode a foreign process is killed right after it is created, so it can run for a
    /// few milliseconds. Strict mode has the kernel refuse to create any child process at all, which
    /// also stops the game's own web browser helper. Neither mode sees processes that Windows itself
    /// starts on the game's behalf (WMI, scheduled tasks, COM servers).
    /// </remarks>
    public sealed partial class GameGuard : IDisposable
    {
        // The game legitimately opens the system web browser for community links (gFunc_openBrowserUrl). Those
        // are not an attack, so when a foreign child is one of these — and it is the real installed browser,
        // not something dropped into the game folder under a browser's name — it is left alone instead of
        // force-closing the game. A shell or scripting tool (cmd, powershell, wscript, …) is never on this list,
        // so it is always treated as an attack.
        private static readonly string[] BrowserExecutables =
        [
            "msedge.exe", "chrome.exe", "firefox.exe", "iexplore.exe",
            "brave.exe", "opera.exe", "opera_gx.exe", "vivaldi.exe",
        ];

        private const uint SweepIntervalMs = 250;

        private readonly HashSet<string> _allowed = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<FileStream> _locks = [];
        private readonly HashSet<uint> _handled = [];
        private readonly List<string> _blocked = [];
        private readonly LogSink _log;
        private readonly bool _killOnForeign;
        private readonly TaskCompletionSource<IReadOnlyList<string>> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private SafeFileHandle? _job;
        private SafeFileHandle? _port;
        private string _gameDir = "";

        /// <summary>Completes when the last game process exits, with the paths that were blocked.</summary>
        public Task<IReadOnlyList<string>> Completion => _completion.Task;

        /// <summary>Set when the watchdog force-closed the game; names what tripped it.</summary>
        public string? KillReason { get; private set; }

        /// <summary>PID of the game process the guard started (0 until it is created).</summary>
        public int GamePid { get; private set; }

        private GameGuard(LogSink log, bool killOnForeign)
        {
            _log = log;
            _killOnForeign = killOnForeign;
        }

        /// <param name="killOnForeign">
        /// Watchdog mode: when the game starts any foreign process, force-close the whole game instead of only
        /// killing that one process. The strongest response to a sign of an attack.
        /// </param>
        /// <param name="extraAllowed">
        /// Extra executables to treat as the game, in addition to the five known names. The guard self-test
        /// uses this to run an interpreter (e.g. python.exe) as the game so its child processes are what gets
        /// blocked; the real launcher never passes it.
        /// </param>
        /// <param name="deElevate">
        /// Start the game WITHOUT the launcher's rights. The launcher runs elevated (admin) so it can cut the
        /// network, but the game must not inherit that — otherwise code that gets in through the game would have
        /// admin over the whole PC. When true, the game is started with a SAFER "normal user" token (admin group
        /// removed, medium integrity), matching the privilege it had before the launcher became elevated.
        /// </param>
        /// <param name="fenced">
        /// With <paramref name="deElevate"/>: use a <see cref="FencedToken"/>, which <see cref="GameReadFence"/> stops.
        /// </param>
        public static GameGuard Start(string exePath, string arguments, bool strict, LogSink log,
            bool killOnForeign = false, IEnumerable<string>? extraAllowed = null, bool deElevate = false,
            bool lowIntegrity = false, bool fenced = false)
        {
            var guard = new GameGuard(log, killOnForeign);
            try
            {
                exePath = Path.GetFullPath(exePath);
                string gameDir = Path.GetDirectoryName(exePath)!;
                guard._gameDir = gameDir;
                if (extraAllowed != null)
                    foreach (string path in extraAllowed)
                        guard._allowed.Add(Path.GetFullPath(path));
                guard.LockGameExecutables(gameDir);
                guard.CreateJob();
                guard.CreateGameProcess(exePath, arguments, gameDir, strict, deElevate, lowIntegrity, fenced);
                new Thread(guard.Watch)
                {
                    IsBackground = true,
                    Name = "GameGuard",
                    Priority = ThreadPriority.Highest,
                }.Start();
                return guard;
            }
            catch
            {
                guard.Dispose();
                throw;
            }
        }

        // Holding the files open without write or delete sharing keeps malicious code in the game from
        // replacing an allowed executable with its own.
        private void LockGameExecutables(string gameDir)
        {
            foreach (string path in GameInstall.FindExecutables(gameDir))
            {
                _locks.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
                _allowed.Add(path);
            }
        }

        private void CreateJob()
        {
            _job = CreateJobObjectW(IntPtr.Zero, null);
            if (_job.IsInvalid) throw new Win32Exception();

            _port = CreateIoCompletionPort(new IntPtr(-1), IntPtr.Zero, UIntPtr.Zero, 1);
            if (_port.IsInvalid) throw new Win32Exception();

            var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            if (!SetInformationJobObject(_job, JobObjectExtendedLimitInformation, ref limits,
                    (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
                throw new Win32Exception();

            var association = new JOBOBJECT_ASSOCIATE_COMPLETION_PORT
            {
                CompletionPort = _port.DangerousGetHandle(),
            };
            if (!SetInformationJobObject(_job, JobObjectAssociateCompletionPortInformation, ref association,
                    (uint)Marshal.SizeOf<JOBOBJECT_ASSOCIATE_COMPLETION_PORT>()))
                throw new Win32Exception();
        }

        private void CreateGameProcess(string exePath, string arguments, string gameDir, bool strict, bool deElevate,
            bool lowIntegrity, bool fenced)
        {
            int count = strict ? 3 : 2;
            nuint size = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, count, 0, ref size);
            IntPtr attributes = Marshal.AllocHGlobal((nint)size);
            IntPtr values = Marshal.AllocHGlobal(24);
            bool initialized = false;
            try
            {
                if (!InitializeProcThreadAttributeList(attributes, count, 0, ref size)) throw new Win32Exception();
                initialized = true;

                // The process is in the job from its first instruction, so it cannot start anything before that.
                Marshal.WriteIntPtr(values, 0, _job!.DangerousGetHandle());
                SetAttribute(attributes, PROC_THREAD_ATTRIBUTE_JOB_LIST, values, (nuint)IntPtr.Size);

                Marshal.WriteInt64(values, 8, MITIGATION_IMAGE_LOAD_NO_REMOTE);
                SetAttribute(attributes, PROC_THREAD_ATTRIBUTE_MITIGATION_POLICY, values + 8, sizeof(long));

                if (strict)
                {
                    Marshal.WriteInt32(values, 16, PROCESS_CREATION_CHILD_PROCESS_RESTRICTED);
                    SetAttribute(attributes, PROC_THREAD_ATTRIBUTE_CHILD_PROCESS_POLICY, values + 16, sizeof(int));
                }

                var startup = new STARTUPINFOEXW { lpAttributeList = attributes };
                startup.StartupInfo.cb = (uint)Marshal.SizeOf<STARTUPINFOEXW>();
                var commandLine = new StringBuilder($"\"{exePath}\" {arguments}");

                PROCESS_INFORMATION process;
                if (deElevate)
                {
                    // Launch the game WITHOUT the launcher's admin rights, using a SAFER "normal user" token
                    // (admin group removed, medium integrity). The job/mitigation/child-policy attribute list
                    // still applies, so the guard keeps working.
                    using var token = fenced
                        ? FencedToken.Create(lowIntegrity, _log)
                        : new SafeAccessTokenHandle(NormalUserToken.Create(lowIntegrity, _log));
                    if (!CreateProcessAsUserW(token.DangerousGetHandle(), exePath, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                            EXTENDED_STARTUPINFO_PRESENT, IntPtr.Zero, gameDir, ref startup, out process))
                        throw new Win32Exception();
                    _log.Info($"Game started without admin rights ({(fenced ? "fenced" : "normal-user")} token, {(lowIntegrity ? "Low" : "Medium")} integrity)");
                }
                else if (!CreateProcessW(exePath, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                        EXTENDED_STARTUPINFO_PRESENT, IntPtr.Zero, gameDir, ref startup, out process))
                    throw new Win32Exception();

                GamePid = (int)process.dwProcessId;
                CloseHandle(process.hThread);
                CloseHandle(process.hProcess);
            }
            finally
            {
                if (initialized) DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(values);
                Marshal.FreeHGlobal(attributes);
            }
        }

        private static void SetAttribute(IntPtr list, nuint attribute, IntPtr value, nuint size)
        {
            if (!UpdateProcThreadAttribute(list, 0, attribute, value, size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception();
        }

        private void Watch()
        {
            try
            {
                while (true)
                {
                    bool received = GetQueuedCompletionStatus(_port!, out uint message, out _, out IntPtr pid, SweepIntervalMs);
                    if (received && message == JOB_OBJECT_MSG_NEW_PROCESS)
                    {
                        Inspect((uint)pid.ToInt64());
                        continue;
                    }

                    // Windows does not guarantee delivery of job messages, so also check the process list.
                    if (!Sweep()) break;
                }
                _completion.TrySetResult(_blocked);
            }
            catch (Exception ex)
            {
                _completion.TrySetException(ex);
            }
            finally
            {
                Dispose();
            }
        }

        /// <returns>False once the job has no processes left.</returns>
        private bool Sweep()
        {
            var running = ProcessIds();
            _handled.IntersectWith(running);
            foreach (uint pid in running)
                if (!_handled.Contains(pid)) Inspect(pid);
            return running.Count > 0;
        }

        /// <summary>Every process in the job, including one about to be blocked. Empty once the game has exited.</summary>
        public IReadOnlyCollection<uint> ProcessIds()
        {
            const int maxProcesses = 1024;
            int size = 8 + maxProcesses * IntPtr.Size;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!QueryInformationJobObject(_job!, JobObjectBasicProcessIdList, buffer, (uint)size, IntPtr.Zero))
                    throw new Win32Exception();

                int count = Marshal.ReadInt32(buffer, 4);
                var running = new HashSet<uint>();
                for (int i = 0; i < count; i++)
                    running.Add((uint)Marshal.ReadIntPtr(buffer, 8 + i * IntPtr.Size).ToInt64());
                return running;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private void Inspect(uint pid)
        {
            using var process = ProcessImage.Open(PROCESS_TERMINATE | ProcessImage.QueryLimitedInformation, false, pid);
            if (process.IsInvalid)
            {
                _log.Info($"Process {pid} ended before it could be identified");
                return;
            }

            // The id may already belong to an unrelated process if the original one has exited.
            if (!IsProcessInJob(process, _job!, out bool inJob) || !inJob) return;

            string path = ProcessImage.PathOf(process) ?? "(unknown)";
            if (_allowed.Contains(path))
            {
                _handled.Add(pid);
                return;
            }

            // The game opening the user's real web browser is a normal community-link action, not an attack.
            // Only trust a browser that lives outside the game folder, so a payload dropped into the game
            // folder under a browser's name (e.g. a fake chrome.exe) is still treated as foreign and killed.
            if (IsRealBrowser(path))
            {
                _handled.Add(pid);
                _log.Info($"allowed browser {path} (pid {pid})");
                return;
            }

            // Fails when the process is already exiting. If it is not, the next sweep tries again.
            if (!TerminateProcess(process, 1)) return;
            _handled.Add(pid);
            _blocked.Add(path);
            _log.Attack($"BLOCKED {path} (pid {pid})");

            // Watchdog: a foreign process is a sign of an attack — force-close the whole game.
            if (_killOnForeign) KillAll($"game started a foreign program: {path}");
        }

        private bool IsRealBrowser(string path)
        {
            string name = Path.GetFileName(path);
            if (!BrowserExecutables.Any(b => string.Equals(b, name, StringComparison.OrdinalIgnoreCase)))
                return false;
            // Reject anything inside the game folder — a trusted browser is installed elsewhere.
            string full = Path.GetFullPath(path);
            string root = _gameDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                          + Path.DirectorySeparatorChar;
            return !full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Force-close the whole game immediately. Safe to call from any thread (the proxy and the file
        /// watchdog call it). The first reason wins; terminating the job ends every game process at once, and
        /// the watch loop then completes.
        /// </summary>
        public void KillAll(string reason)
        {
            lock (_lock)
            {
                if (KillReason != null) return;
                KillReason = reason;
            }
            _log.Attack($"KILL game: {reason}");
            var job = _job;
            if (job != null && !job.IsInvalid) TerminateJobObject(job, 1);
        }

        private readonly object _lock = new();

        public void Dispose()
        {
            _job?.Dispose();
            _port?.Dispose();
            foreach (var file in _locks) file.Dispose();
        }
    }
}
