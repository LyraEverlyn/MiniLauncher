using System.ComponentModel;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Watches for the game connecting to Mini World's developer/studio hub and force-closes the game the
    /// moment it does.
    /// </summary>
    /// <remarks>
    /// The game's "dev-to-game" bridge (the <c>__dev_to_game_*</c> globals in scriptsupport.lua) exposes
    /// <c>client.dohttp</c>/<c>dostring</c>/<c>dofile</c> — fetch-a-URL-and-run, run-a-string, read-a-file-and-run
    /// — to whatever drives the bridge. The bridge is a WebSocket the game dials OUT to a fixed hub
    /// (<c>ws://120.24.63.165:4000</c>, with a dev HTTP port 4103), and it only runs when the client is in
    /// developer mode. A normal retail client never connects there, so a connection to that address while
    /// playing is treated as a sign that the remote-code path is live, and the game is force-closed at once.
    ///
    /// This works in any network-filter mode (it does not need the strict WFP firewall or the HTTP proxy, which
    /// a raw WebSocket to a bare IP bypasses). Only connections owned by a game executable trip it, so a
    /// separate studio/editor process the player runs themselves is left alone.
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

        private readonly IPAddress[] _hubIps;
        private readonly Action<string> _log;
        private readonly Action<string> _onContact;
        private readonly Func<uint, string?> _resolvePid;
        private readonly Func<IEnumerable<(IPAddress Remote, uint Pid)>> _connections;
        private readonly CancellationTokenSource _cts = new();
        private int _tripped;

        /// <param name="onContact">
        /// Called once, with a human reason, the first time a game process connects to the hub. Wire this to the
        /// guard's force-close.
        /// </param>
        /// <param name="hubIps">Hub addresses to watch; defaults to <see cref="DefaultHubIps"/>.</param>
        /// <param name="resolvePid">
        /// Maps an owning process id to its executable path, for the test to inject a fake. The real launcher
        /// uses the OS.
        /// </param>
        /// <param name="connections">
        /// Source of current TCP connections (remote address + owning pid), for the test to inject a fake. The
        /// real launcher reads them from the OS.
        /// </param>
        public DevBridgeWatchdog(Action<string> onContact, Action<string>? log = null,
            IEnumerable<string>? hubIps = null, Func<uint, string?>? resolvePid = null,
            Func<IEnumerable<(IPAddress Remote, uint Pid)>>? connections = null)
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
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    foreach ((IPAddress remote, uint pid) in _connections())
                    {
                        if (!IsHub(remote)) continue;
                        string? path = _resolvePid(pid);
                        if (!IsGameExecutable(path)) continue;
                        Trip($"game connected to the Mini World dev-bridge hub {remote} " +
                             $"(pid {pid}{(path != null ? ", " + Path.GetFileName(path) : "")}) — " +
                             "this is the remote-code (dohttp/dostring) channel");
                        return;
                    }
                }
                catch (Exception ex)
                {
                    _log($"(dev-bridge watchdog poll failed: {ex.Message})");
                }
                _cts.Token.WaitHandle.WaitOne(PollIntervalMs);
            }
        }

        private void Trip(string reason)
        {
            if (Interlocked.Exchange(ref _tripped, 1) != 0) return;
            _onContact(reason);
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

        private IEnumerable<(IPAddress Remote, uint Pid)> EnumerateTcpConnections()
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
                    if (row.state is MIB_TCP_STATE_ESTAB or MIB_TCP_STATE_SYN_SENT)
                        yield return (FromMibAddr(row.dwRemoteAddr), row.dwOwningPid);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(table);
            }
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
            _cts.Cancel();
            _cts.Dispose();
        }

        private const uint AF_INET = 2;
        private const int TCP_TABLE_OWNER_PID_ALL = 5;
        private const uint MIB_TCP_STATE_SYN_SENT = 3;
        private const uint MIB_TCP_STATE_ESTAB = 5;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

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

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size,
            [MarshalAs(UnmanagedType.Bool)] bool order, uint af, int tableClass, uint reserved);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags,
            StringBuilder path, ref uint size);
    }
}
