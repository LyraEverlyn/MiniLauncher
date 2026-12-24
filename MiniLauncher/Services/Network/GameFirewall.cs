using System.IO;
using System.Net;
using System.Runtime.InteropServices;

namespace MiniLauncher.Services
{
    /// <summary>
    /// A Windows Filtering Platform firewall that applies only to the game's own executables: they may reach
    /// the permitted IPv4 ranges and loopback, and nothing else. No other program on the machine is affected.
    /// Needs administrator rights, so it runs in the elevated helper (see <see cref="FirewallHelper"/>).
    /// </summary>
    /// <remarks>
    /// Windows deletes every filter when this process ends, even if it crashes; see <see cref="WfpSession"/>.
    /// </remarks>
    public sealed class GameFirewall : IDisposable
    {
        private readonly HashSet<ulong> _blockFilters = [];
        private readonly Action<string>? _onBlocked;
        // Held in a field so the garbage collector cannot free it while Windows still calls it.
        private readonly NetEventCallback _callback;
        private readonly WfpSession _session;
        private IntPtr _subscription;

        /// <param name="executables">Full paths of the game's executables.</param>
        /// <param name="allowed">IPv4 ranges the game may reach.</param>
        /// <param name="onBlocked">Called with "tcp 1.2.3.4:80 game.exe" for each connection refused.</param>
        /// <param name="blockAll">
        /// Cut the game off entirely: add only block filters, no permit. Used by the emergency mode. The game
        /// reaches the network through the launcher's loopback proxy, so NOTHING is permitted here — not even
        /// loopback — or the game would stay online. With blockAll the <paramref name="allowed"/> list is ignored.
        /// </param>
        public GameFirewall(IReadOnlyCollection<string> executables, IReadOnlyCollection<IpRange> allowed,
            Action<string>? onBlocked = null, bool blockAll = false)
        {
            _onBlocked = onBlocked;
            _callback = OnNetEvent;
            _session = new WfpSession(executables, "MiniLauncher strict firewall", session =>
            {
                foreach (Guid layer in new[] { WfpSession.LayerConnectV4, WfpSession.LayerAcceptV4 })
                {
                    if (!blockAll) session.AddFilter(layer, PermitName, permit: true, v4: allowed);
                    AddBlock(session, layer);
                }
                foreach (Guid layer in new[] { WfpSession.LayerConnectV6, WfpSession.LayerAcceptV6 })
                {
                    if (!blockAll)
                        session.AddFilter(layer, PermitName, permit: true, v6: IPAddress.IPv6Loopback.GetAddressBytes());
                    AddBlock(session, layer);
                }
            });
            if (onBlocked == null) return;
            try
            {
                // Reporting only. The filters protect the machine whether or not this succeeds.
                var subscription = new FWPM_NET_EVENT_SUBSCRIPTION0();
                uint error = FwpmNetEventSubscribe1(_session.Engine, ref subscription, _callback, IntPtr.Zero, out _subscription);
                if (error != 0) onBlocked($"(cannot report blocked addresses, error 0x{error:X})");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private const string PermitName = "MiniLauncher: permit game";

        private void AddBlock(WfpSession session, Guid layer)
        {
            ulong id = session.AddFilter(layer, "MiniLauncher: block game", permit: false);
            lock (_blockFilters) _blockFilters.Add(id);
        }

        // Runs on a Windows thread: an exception must never leave this method.
        private void OnNetEvent(IntPtr context, IntPtr netEvent)
        {
            try
            {
                var e = Marshal.PtrToStructure<FWPM_NET_EVENT2>(netEvent);
                if (e.type != FWPM_NET_EVENT_TYPE_CLASSIFY_DROP || e.detail == IntPtr.Zero) return;
                ulong filterId = (ulong)Marshal.ReadInt64(e.detail); // first field of FWPM_NET_EVENT_CLASSIFY_DROP2
                lock (_blockFilters) if (!_blockFilters.Contains(filterId)) return;

                IPAddress remote = e.ipVersion == 0
                    ? new IPAddress([(byte)(e.remoteAddr[3]), e.remoteAddr[2], e.remoteAddr[1], e.remoteAddr[0]])
                    : new IPAddress(e.remoteAddr);
                string protocol = e.ipProtocol switch { 6 => "tcp", 17 => "udp", byte p => $"proto{p}" };
                string app = e.appIdSize > 2 && e.appIdData != IntPtr.Zero
                    ? Path.GetFileName(Marshal.PtrToStringUni(e.appIdData, (int)e.appIdSize / 2).TrimEnd('\0')) : "?";
                _onBlocked?.Invoke($"{protocol} {new IPEndPoint(remote, e.remotePort)} {app}");
            }
            catch { }
        }

        public void Dispose()
        {
            if (_subscription != IntPtr.Zero) FwpmNetEventUnsubscribe0(_session.Engine, _subscription);
            _subscription = IntPtr.Zero;
            _session.Dispose();
        }

        private const uint FWPM_NET_EVENT_TYPE_CLASSIFY_DROP = 3;

        // The layouts below are the 64-bit ones; the launcher is only built for x64.
        [StructLayout(LayoutKind.Sequential)]
        private struct FWPM_NET_EVENT_SUBSCRIPTION0
        {
            public IntPtr enumTemplate; // null = every event
            public uint flags;
            public Guid sessionKey;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FWPM_NET_EVENT2
        {
            public long timeStamp;
            public uint flags;
            public uint ipVersion; // 0 = IPv4, 1 = IPv6
            public byte ipProtocol;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)] public uint[] localAddr;
            // The IPv4 form is a host-order integer in the first four bytes.
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] remoteAddr;
            public ushort localPort, remotePort;
            public uint scopeId;
            private uint _padding; // the app id is an 8-byte-aligned structure of its own
            public uint appIdSize;
            public IntPtr appIdData;
            public IntPtr userId;
            public uint addressFamily;
            public IntPtr packageSid;
            public uint type;
            public IntPtr detail;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void NetEventCallback(IntPtr context, IntPtr netEvent);

        [DllImport("fwpuclnt.dll")]
        private static extern uint FwpmNetEventSubscribe1(IntPtr engine, ref FWPM_NET_EVENT_SUBSCRIPTION0 subscription,
            NetEventCallback callback, IntPtr context, out IntPtr events);
        [DllImport("fwpuclnt.dll")] private static extern uint FwpmNetEventUnsubscribe0(IntPtr engine, IntPtr events);
    }
}
