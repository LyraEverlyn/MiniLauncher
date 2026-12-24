using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Watches for the game connecting to Mini World's developer/studio hub and cuts that connection,
    /// without closing the game.
    /// </summary>
    /// <remarks>
    /// The game's "dev-to-game" bridge (the <c>__dev_to_game_*</c> globals in scriptsupport.lua) exposes
    /// <c>client.dohttp</c>/<c>dostring</c>/<c>dofile</c> — fetch-a-URL-and-run, run-a-string, read-a-file-and-run
    /// — to whatever drives the bridge. The bridge is a WebSocket the game dials OUT to a fixed hub
    /// (<c>ws://120.24.63.165:4000</c>, with a dev HTTP port 4103), and it only runs when the client is in
    /// developer mode. A normal retail client never connects there.
    ///
    /// On contact the watchdog logs a warning and aborts that one TCP connection (best effort: needs the
    /// launcher to be elevated), leaving the rest of the game running. It keeps watching and cuts the link
    /// again if it reconnects. It does not force-close the game — that response is reserved for clearer attack
    /// signs (a dropped executable, a shell, a logon-persistence change). It works in any network-filter mode
    /// (a raw WebSocket to a bare IP bypasses the HTTP proxy) and only acts on connections owned by a game
    /// executable, so a separate studio/editor process the player runs themselves is left alone.
    /// </remarks>
    public sealed class DevBridgeWatchdog : IDisposable
    {
        /// <summary>Fixed addresses of Mini World's dev/studio hub (from the decompiled config.lua).</summary>
        public static readonly string[] DefaultHubIps = ["120.24.63.165"];

        private static readonly string[] GameExecutableNames =
        [
            "MiniGameApp.exe", "minigameapppc.exe", "iworldpc.exe",
            "MicroMiniNew.exe", "microminiforwebbrowser.exe",
        ];

        private const int PollIntervalMs = 300;

        /// <summary>A current TCP connection: the remote address, the owning process, and how to abort it.</summary>
        public readonly record struct Conn(IPAddress Remote, uint Pid, Action? Sever);

        private readonly IPAddress[] _hubIps;
        private readonly Action<string> _log;
        private readonly Action<string>? _onContact;
        private readonly Func<uint, string?> _resolvePid;
        private readonly Func<IEnumerable<Conn>> _connections;
        private readonly CancellationTokenSource _cts = new();
        private int _warned;

        /// <summary>Set the first time a game process is seen reaching the hub; names what was cut.</summary>
        public string? ContactReason { get; private set; }

        /// <param name="onContact">
        /// Called once, with a human reason, the first time a game process connects to the hub. Wire this to a
        /// log/warning — NOT to a force-close.
        /// </param>
        /// <param name="hubIps">Hub addresses to watch; defaults to <see cref="DefaultHubIps"/>.</param>
        /// <param name="resolvePid">Maps an owning pid to its executable path; the test injects a fake.</param>
        /// <param name="connections">Source of current TCP connections; the test injects a fake.</param>
        public DevBridgeWatchdog(Action<string>? onContact = null, Action<string>? log = null,
            IEnumerable<string>? hubIps = null, Func<uint, string?>? resolvePid = null,
            Func<IEnumerable<Conn>>? connections = null)
        {
            _onContact = onContact;
            _log = log ?? (_ => { });
            _hubIps = (hubIps ?? DefaultHubIps).Select(IPAddress.Parse).ToArray();
            _resolvePid = resolvePid ?? ResolveProcessPath;
            _connections = connections ?? EnumerateTcpConnections;
            new Thread(Watch) { IsBackground = true, Name = "DevBridgeWatchdog" }.Start();
        }

        private void Watch()
        {
            // The whole loop is guarded: Dispose() cancels and disposes the token source from another
            // thread, and if that races with a read of the token here the WaitHandle is already gone. An
            // unhandled exception on this background thread would take the launcher down with it, so a
            // dispose-race must exit quietly instead.
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        foreach (Conn conn in _connections())
                        {
                            if (!IsHub(conn.Remote)) continue;
                            string? path = _resolvePid(conn.Pid);
                            if (!IsGameExecutable(path)) continue;
                            Handle(conn, path);
                        }
                    }
                    catch (Exception ex)
                    {
                        _log($"(dev-bridge watchdog poll failed: {ex.Message})");
                    }
                    _cts.Token.WaitHandle.WaitOne(PollIntervalMs);
                }
            }
            catch (ObjectDisposedException) { /* disposed during shutdown — stop quietly */ }
            catch (OperationCanceledException) { /* cancelled during shutdown — stop quietly */ }
            catch (Exception ex) { _log($"(dev-bridge watchdog stopped: {ex.Message})"); }
        }

        // Cut the link every time it appears; warn (and remember) only on the first contact, to avoid log spam.
        private void Handle(Conn conn, string? path)
        {
            string reason = $"game connected to the Mini World dev-bridge hub {conn.Remote} " +
                            $"(pid {conn.Pid}{(path != null ? ", " + Path.GetFileName(path) : "")}) — " +
                            "the remote-code (dohttp/dostring) channel; cutting the connection";
            if (Interlocked.Exchange(ref _warned, 1) == 0)
            {
                ContactReason = reason;
                _log($"WARNING: {reason}");
                _onContact?.Invoke(reason);
            }
            conn.Sever?.Invoke();
        }

        private bool IsHub(IPAddress remote) => Array.Exists(_hubIps, ip => ip.Equals(remote));

        /// <summary>A connection is only an attack sign when a game executable owns it.</summary>
        internal static bool IsGameExecutable(string? path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string name = Path.GetFileName(path);
            return GameExecutableNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Builds an <see cref="IPAddress"/> from a MIB row's network-byte-order address field.</summary>
        internal static IPAddress FromMibAddr(uint dwAddr) => new(BitConverter.GetBytes(dwAddr));

        private IEnumerable<Conn> EnumerateTcpConnections()
        {
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
            if (size == 0) yield break;
            IntPtr table = Marshal.AllocHGlobal(size);
            try
            {
                uint error = GetExtendedTcpTable(table, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
                if (error != 0) yield break;
                int count = Marshal.ReadInt32(table);
                int rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();
                IntPtr rows = table + 4;
                for (int i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(rows + i * rowSize);
                    // Established or still connecting — either way it is reaching the hub.
                    if (row.state is not (MIB_TCP_STATE_ESTAB or MIB_TCP_STATE_SYN_SENT)) continue;
                    MIB_TCPROW_OWNER_PID r = row;
                    yield return new Conn(FromMibAddr(r.dwRemoteAddr), r.dwOwningPid, () => Sever(r));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(table);
            }
        }

        // Abort one connection by setting its TCB to DELETE. Needs admin; if the launcher is not elevated this
        // fails and the warning in the log is the only effect, so the log line is the honest signal.
        private void Sever(MIB_TCPROW_OWNER_PID owner)
        {
            var row = new MIB_TCPROW
            {
                dwState = MIB_TCP_STATE_DELETE_TCB,
                dwLocalAddr = owner.dwLocalAddr,
                dwLocalPort = owner.dwLocalPort,
                dwRemoteAddr = owner.dwRemoteAddr,
                dwRemotePort = owner.dwRemotePort,
            };
            uint result = SetTcpEntry(ref row);
            if (result == 0)
                _log("dev-bridge connection cut (SetTcpEntry ok)");
            else
                _log($"(could not cut dev-bridge connection, error {result}" +
                     (result == ERROR_ACCESS_DENIED ? " — run the launcher as administrator to cut it" : "") + ")");
        }

        private static string? ResolveProcessPath(uint pid)
        {
            using var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (process.IsInvalid) return null;
            var buffer = new StringBuilder(32768);
            uint length = (uint)buffer.Capacity;
            return QueryFullProcessImageNameW(process, 0, buffer, ref length) ? buffer.ToString() : null;
        }

        public void Dispose()
        {
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { }
            _cts.Dispose();
        }

        private const uint AF_INET = 2;
        private const int TCP_TABLE_OWNER_PID_ALL = 5;
        private const uint MIB_TCP_STATE_SYN_SENT = 3;
        private const uint MIB_TCP_STATE_ESTAB = 5;
        private const uint MIB_TCP_STATE_DELETE_TCB = 12;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint ERROR_ACCESS_DENIED = 5;

        [StructLayout(LayoutKind.Sequential)]
        private struct MIB_TCPROW_OWNER_PID
        {
            public uint state;
            public uint dwLocalAddr;
            public uint dwLocalPort;
            public uint dwRemoteAddr;
            public uint dwRemotePort;
            public uint dwOwningPid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MIB_TCPROW
        {
            public uint dwState;
            public uint dwLocalAddr;
            public uint dwLocalPort;
            public uint dwRemoteAddr;
            public uint dwRemotePort;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size,
            [MarshalAs(UnmanagedType.Bool)] bool order, uint af, int tableClass, uint reserved);

        [DllImport("iphlpapi.dll")]
        private static extern uint SetTcpEntry(ref MIB_TCPROW row);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags,
            StringBuilder path, ref uint size);
    }
}
