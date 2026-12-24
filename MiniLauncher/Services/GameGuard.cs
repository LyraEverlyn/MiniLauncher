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
    public sealed class GameGuard : IDisposable
    {
        private static readonly string[] GameExecutables =
        [
            "MiniGameApp.exe",
            "minigameapppc.exe",
            "iworldpc.exe",
            "MicroMiniNew.exe",
            "microminiforwebbrowser.exe",
        ];

        /// <summary>The game's own executables that exist in its folder, as full paths.</summary>
        public static string[] FindGameExecutables(string gameDir) =>
            GameExecutables.Select(name => Path.Combine(gameDir, name)).Where(File.Exists).ToArray();

        /// <summary>
        /// Names (without .exe) of game processes currently running. When the launcher has just opened and sees
        /// the game already running, the game was started OUTSIDE the launcher and so has none of its protection.
        /// </summary>
        public static List<string> RunningGameProcessNames()
        {
            var found = new List<string>();
            foreach (string exe in GameExecutables)
            {
                string stem = Path.GetFileNameWithoutExtension(exe);
                try
                {
                    if (System.Diagnostics.Process.GetProcessesByName(stem).Length > 0 && !found.Contains(stem))
                        found.Add(stem);
                }
                catch { /* a process may exit mid-enumeration — ignore */ }
            }
            return found;
        }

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
        private readonly Action<string> _log;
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

        private GameGuard(Action<string> log, bool killOnForeign)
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
        public static GameGuard Start(string exePath, string arguments, bool strict, Action<string> log,
            bool killOnForeign = false, IEnumerable<string>? extraAllowed = null, bool deElevate = false,
            bool lowIntegrity = false)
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
                guard.CreateGameProcess(exePath, arguments, gameDir, strict, deElevate, lowIntegrity);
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
            foreach (string path in FindGameExecutables(gameDir))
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
            bool lowIntegrity)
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
                    IntPtr token = CreateNormalUserToken(lowIntegrity);
                    try
                    {
                        if (!CreateProcessAsUserW(token, exePath, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                                EXTENDED_STARTUPINFO_PRESENT, IntPtr.Zero, gameDir, ref startup, out process))
                            throw new Win32Exception();
                        _log($"Game started without admin rights (normal-user token, {(lowIntegrity ? "Low" : "Medium")} integrity)");
                    }
                    finally { CloseHandle(token); }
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

        // A primary token for a plain, non-administrator user. SAFER's NORMALUSER level makes the Administrators
        // group deny-only and strips privileges, so the game cannot act as admin. SAFER does NOT reliably lower
        // the integrity label, so we also set it to Medium explicitly — otherwise a child of the elevated
        // launcher could still run at High integrity. The caller closes the returned handle.
        private IntPtr CreateNormalUserToken(bool low)
        {
            if (!SaferCreateLevel(SAFER_SCOPEID_USER, SAFER_LEVELID_NORMALUSER, SAFER_LEVEL_OPEN,
                    out IntPtr level, IntPtr.Zero))
                throw new Win32Exception();
            try
            {
                if (!SaferComputeTokenFromLevel(level, IntPtr.Zero, out IntPtr token, 0, IntPtr.Zero))
                    throw new Win32Exception();
                SetIntegrity(token, low);
                return token;
            }
            finally { SaferCloseLevel(level); }
        }

        // Force the token's integrity level down to Low or Medium (the level the game process runs at). Low is the
        // strongest: a Low process cannot write outside Low-labelled folders. Best-effort: if it fails the game
        // still launches without admin (admin group is deny-only), just at a higher integrity than ideal, so we
        // log rather than abort.
        private void SetIntegrity(IntPtr token, bool low)
        {
            // Mandatory Level SID S-1-16-RID: revision 1, 1 sub-authority, authority 16, RID 0x1000 (Low) or
            // 0x2000 (Medium).
            byte rid = low ? (byte)0x10 : (byte)0x20;
            byte[] sid = [1, 1, 0, 0, 0, 0, 0, 16, 0x00, rid, 0x00, 0x00];
            IntPtr pSid = Marshal.AllocHGlobal(sid.Length);
            IntPtr pLabel = IntPtr.Zero;
            try
            {
                Marshal.Copy(sid, 0, pSid, sid.Length);
                var label = new TOKEN_MANDATORY_LABEL
                {
                    Label = new SID_AND_ATTRIBUTES { Sid = pSid, Attributes = SE_GROUP_INTEGRITY },
                };
                int structSize = Marshal.SizeOf<TOKEN_MANDATORY_LABEL>();
                pLabel = Marshal.AllocHGlobal(structSize);
                Marshal.StructureToPtr(label, pLabel, false);
                if (!SetTokenInformation(token, TokenIntegrityLevel, pLabel, (uint)(structSize + sid.Length)))
                    _log($"could not lower game token integrity to {(low ? "Low" : "Medium")} (continuing): {new Win32Exception().Message}");
            }
            catch (Exception ex) { _log($"could not lower game token integrity (continuing): {ex.Message}"); }
            finally
            {
                if (pLabel != IntPtr.Zero) Marshal.FreeHGlobal(pLabel);
                Marshal.FreeHGlobal(pSid);
            }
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

                _handled.IntersectWith(running);
                foreach (uint pid in running)
                    if (!_handled.Contains(pid)) Inspect(pid);
                return count > 0;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private void Inspect(uint pid)
        {
            using var process = OpenProcess(PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (process.IsInvalid)
            {
                _log($"Process {pid} ended before it could be identified");
                return;
            }

            // The id may already belong to an unrelated process if the original one has exited.
            if (!IsProcessInJob(process, _job!, out bool inJob) || !inJob) return;

            var buffer = new StringBuilder(32768);
            uint length = (uint)buffer.Capacity;
            string path = QueryFullProcessImageNameW(process, 0, buffer, ref length) ? buffer.ToString() : "(unknown)";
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
                _log($"allowed browser {path} (pid {pid})");
                return;
            }

            // Fails when the process is already exiting. If it is not, the next sweep tries again.
            if (!TerminateProcess(process, 1)) return;
            _handled.Add(pid);
            _blocked.Add(path);
            _log($"BLOCKED {path} (pid {pid})");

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
            _log($"KILL game: {reason}");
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

        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
        private const uint JOB_OBJECT_MSG_NEW_PROCESS = 6;
        private const int JobObjectBasicProcessIdList = 3;
        private const int JobObjectAssociateCompletionPortInformation = 7;
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
        private const uint PROCESS_TERMINATE = 0x0001;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const nuint PROC_THREAD_ATTRIBUTE_MITIGATION_POLICY = 0x00020007;
        private const nuint PROC_THREAD_ATTRIBUTE_JOB_LIST = 0x0002000D;
        private const nuint PROC_THREAD_ATTRIBUTE_CHILD_PROCESS_POLICY = 0x0002000E;
        private const int PROCESS_CREATION_CHILD_PROCESS_RESTRICTED = 1;
        private const long MITIGATION_IMAGE_LOAD_NO_REMOTE = 1L << 52;

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_ASSOCIATE_COMPLETION_PORT
        {
            public IntPtr CompletionKey;
            public IntPtr CompletionPort;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STARTUPINFOW
        {
            public uint cb;
            public IntPtr lpReserved;
            public IntPtr lpDesktop;
            public IntPtr lpTitle;
            public uint dwX;
            public uint dwY;
            public uint dwXSize;
            public uint dwYSize;
            public uint dwXCountChars;
            public uint dwYCountChars;
            public uint dwFillAttribute;
            public uint dwFlags;
            public ushort wShowWindow;
            public ushort cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STARTUPINFOEXW
        {
            public STARTUPINFOW StartupInfo;
            public IntPtr lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeFileHandle CreateIoCompletionPort(IntPtr file, IntPtr existingPort, UIntPtr key, uint threads);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass,
            ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass,
            ref JOBOBJECT_ASSOCIATE_COMPLETION_PORT info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, IntPtr info,
            uint length, IntPtr returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetQueuedCompletionStatus(SafeFileHandle port, out uint bytes, out UIntPtr key,
            out IntPtr overlapped, uint timeoutMs);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref nuint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, IntPtr value,
            nuint size, IntPtr previousValue, IntPtr returnSize);

        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr list);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessW(string applicationName, StringBuilder commandLine,
            IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
            uint creationFlags, IntPtr environment, string currentDirectory, ref STARTUPINFOEXW startupInfo,
            out PROCESS_INFORMATION processInformation);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessAsUserW(IntPtr token, string applicationName, StringBuilder commandLine,
            IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
            uint creationFlags, IntPtr environment, string currentDirectory, ref STARTUPINFOEXW startupInfo,
            out PROCESS_INFORMATION processInformation);

        private const uint SAFER_SCOPEID_USER = 2;
        private const uint SAFER_LEVELID_NORMALUSER = 0x20000;
        private const uint SAFER_LEVEL_OPEN = 1;

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SaferCreateLevel(uint scopeId, uint levelId, uint openFlags,
            out IntPtr levelHandle, IntPtr reserved);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SaferComputeTokenFromLevel(IntPtr levelHandle, IntPtr inAccessToken,
            out IntPtr outAccessToken, uint flags, IntPtr reserved);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SaferCloseLevel(IntPtr levelHandle);

        private const int TokenIntegrityLevel = 25;
        private const uint SE_GROUP_INTEGRITY = 0x00000020;

        [StructLayout(LayoutKind.Sequential)]
        private struct SID_AND_ATTRIBUTES { public IntPtr Sid; public uint Attributes; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_MANDATORY_LABEL { public SID_AND_ATTRIBUTES Label; }

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetTokenInformation(IntPtr token, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job,
            [MarshalAs(UnmanagedType.Bool)] out bool result);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags,
            StringBuilder path, ref uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
