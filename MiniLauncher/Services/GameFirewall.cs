using System.ComponentModel;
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
    /// The WFP session is dynamic: Windows itself deletes every filter when the session closes, including when
    /// this process crashes or is killed. The network can therefore never be left blocked.
    /// </remarks>
    public sealed class GameFirewall : IDisposable
    {
        private static readonly Guid LayerConnectV4 = new("c38d57d1-05a7-4c33-904f-7fbceee60e82");
        private static readonly Guid LayerConnectV6 = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
        private static readonly Guid LayerAcceptV4 = new("e1cd9fe7-f4b5-4273-96c0-592e487b8650");
        private static readonly Guid LayerAcceptV6 = new("a3b42c97-9f04-4672-b87e-cee9c483257f");
        private static readonly Guid ConditionAppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971");
        private static readonly Guid ConditionRemoteAddress = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045");

        private readonly Guid _sublayer = Guid.NewGuid();
        private readonly HashSet<ulong> _blockFilters = [];
        private readonly List<IntPtr> _appIds = [];
        private readonly Action<string>? _onBlocked;
        // Held in a field so the garbage collector cannot free it while Windows still calls it.
        private readonly NetEventCallback _callback;
        private IntPtr _engine;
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
            if (executables.Count == 0) throw new ArgumentException("No game executables.", nameof(executables));
            _onBlocked = onBlocked;
            _callback = OnNetEvent;
            try
            {
                var session = new FWPM_SESSION0 { flags = FWPM_SESSION_FLAG_DYNAMIC, txnWaitTimeoutInMSec = 5000 };
                Check(FwpmEngineOpen0(null, RPC_C_AUTHN_WINNT, IntPtr.Zero, ref session, out _engine));
                foreach (string path in executables)
                {
                    Check(FwpmGetAppIdFromFileName0(path, out IntPtr appId));
                    _appIds.Add(appId);
                }

                // One transaction: either every filter is in place or none is.
                Check(FwpmTransactionBegin0(_engine, 0));
                AddSublayer();
                foreach (Guid layer in new[] { LayerConnectV4, LayerAcceptV4 })
                {
                    if (!blockAll) AddFilter(layer, permit: true, v4: allowed);
                    AddFilter(layer, permit: false);
                }
                foreach (Guid layer in new[] { LayerConnectV6, LayerAcceptV6 })
                {
                    if (!blockAll) AddFilter(layer, permit: true, v6Loopback: true);
                    AddFilter(layer, permit: false);
                }
                Check(FwpmTransactionCommit0(_engine));

                if (onBlocked != null)
                {
                    // Reporting only. The filters protect the machine whether or not this succeeds.
                    var subscription = new FWPM_NET_EVENT_SUBSCRIPTION0();
                    uint error = FwpmNetEventSubscribe1(_engine, ref subscription, _callback, IntPtr.Zero, out _subscription);
                    if (error != 0) onBlocked($"(cannot report blocked addresses, error 0x{error:X})");
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void AddSublayer()
        {
            IntPtr name = Marshal.StringToHGlobalUni("MiniLauncher strict firewall");
            try
            {
                var sublayer = new FWPM_SUBLAYER0 { subLayerKey = _sublayer, name = name, weight = 0xFFFF };
                Check(FwpmSubLayerAdd0(_engine, ref sublayer, IntPtr.Zero));
            }
            finally { Marshal.FreeHGlobal(name); }
        }

        // Conditions on the same field are ORed and different fields are ANDed, so one filter reads as
        // "(any game executable) and (any listed address)".
        private void AddFilter(Guid layer, bool permit, IReadOnlyCollection<IpRange>? v4 = null, bool v6Loopback = false)
        {
            var allocations = new List<IntPtr>();
            IntPtr Alloc<T>(T value) where T : struct
            {
                IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf<T>());
                allocations.Add(p);
                Marshal.StructureToPtr(value, p, false);
                return p;
            }

            try
            {
                var conditions = new List<FWPM_FILTER_CONDITION0>();
                foreach (IntPtr appId in _appIds)
                    conditions.Add(new() { fieldKey = ConditionAppId, valueType = FWP_BYTE_BLOB_TYPE, value = appId });
                foreach (var range in v4 ?? [])
                    conditions.Add(new()
                    {
                        fieldKey = ConditionRemoteAddress,
                        valueType = FWP_V4_ADDR_MASK,
                        value = Alloc(new FWP_V4_ADDR_AND_MASK { addr = range.Network, mask = range.Mask }),
                    });
                if (v6Loopback)
                    conditions.Add(new()
                    {
                        fieldKey = ConditionRemoteAddress,
                        valueType = FWP_V6_ADDR_MASK,
                        value = Alloc(new FWP_V6_ADDR_AND_MASK { addr = IPAddress.IPv6Loopback.GetAddressBytes(), prefixLength = 128 }),
                    });
                // Without an address condition a permit would open everything, so refuse to build one.
                if (permit && conditions.Count == _appIds.Count)
                    throw new ArgumentException("The list of permitted addresses is empty.");

                int size = Marshal.SizeOf<FWPM_FILTER_CONDITION0>();
                IntPtr array = Marshal.AllocHGlobal(size * conditions.Count);
                allocations.Add(array);
                for (int i = 0; i < conditions.Count; i++) Marshal.StructureToPtr(conditions[i], array + i * size, false);
                IntPtr name = Marshal.StringToHGlobalUni(permit ? "MiniLauncher: permit game" : "MiniLauncher: block game");
                allocations.Add(name);

                var filter = new FWPM_FILTER0
                {
                    name = name,
                    layerKey = layer,
                    subLayerKey = _sublayer,
                    weightType = FWP_UINT8,
                    weight = permit ? 10u : 1u,
                    numFilterConditions = (uint)conditions.Count,
                    filterCondition = array,
                    actionType = permit ? FWP_ACTION_PERMIT : FWP_ACTION_BLOCK,
                };
                Check(FwpmFilterAdd0(_engine, ref filter, IntPtr.Zero, out ulong id));
                if (!permit) lock (_blockFilters) _blockFilters.Add(id);
            }
            finally { foreach (IntPtr p in allocations) Marshal.FreeHGlobal(p); }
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
            if (_engine != IntPtr.Zero)
            {
                if (_subscription != IntPtr.Zero) FwpmNetEventUnsubscribe0(_engine, _subscription);
                FwpmEngineClose0(_engine); // removes the filters, and rolls back an unfinished transaction
                _subscription = _engine = IntPtr.Zero;
            }
            for (int i = 0; i < _appIds.Count; i++)
            {
                IntPtr p = _appIds[i];
                FwpmFreeMemory0(ref p);
            }
            _appIds.Clear();
        }

        private static void Check(uint error)
        {
            if (error != 0) throw new Win32Exception(unchecked((int)error), $"Windows firewall error 0x{error:X8}");
        }

        private const uint RPC_C_AUTHN_WINNT = 10;
        private const uint FWPM_SESSION_FLAG_DYNAMIC = 1;
        private const uint FWP_UINT8 = 1;
        private const uint FWP_BYTE_BLOB_TYPE = 12;
        private const uint FWP_V4_ADDR_MASK = 0x100;
        private const uint FWP_V6_ADDR_MASK = 0x101;
        private const uint FWP_ACTION_BLOCK = 0x1001;
        private const uint FWP_ACTION_PERMIT = 0x1002;
        private const uint FWPM_NET_EVENT_TYPE_CLASSIFY_DROP = 3;

        // The layouts below are the 64-bit ones; the launcher is only built for x64.
        [StructLayout(LayoutKind.Sequential)]
        private struct FWPM_SESSION0
        {
            public Guid sessionKey;
            public IntPtr name, description;
            public uint flags;
            public uint txnWaitTimeoutInMSec;
            public uint processId;
            public IntPtr sid;
            public IntPtr username;
            public int kernelMode;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FWPM_SUBLAYER0
        {
            public Guid subLayerKey;
            public IntPtr name, description;
            public uint flags;
            public IntPtr providerKey;
            public uint providerDataSize;
            public IntPtr providerData;
            public ushort weight;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FWPM_FILTER_CONDITION0
        {
            public Guid fieldKey;
            public uint matchType; // 0 = equal
            private uint _padding; // the value is an 8-byte-aligned structure of its own
            public uint valueType;
            public IntPtr value;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FWPM_FILTER0
        {
            public Guid filterKey;
            public IntPtr name, description;
            public uint flags;
            public IntPtr providerKey;
            public uint providerDataSize;
            public IntPtr providerData;
            public Guid layerKey;
            public Guid subLayerKey;
            public uint weightType;
            public ulong weight;
            public uint numFilterConditions;
            public IntPtr filterCondition;
            public uint actionType;
            public Guid actionFilterType;
            public ulong context, context2;
            public IntPtr reserved;
            public ulong filterId;
            public uint effectiveWeightType;
            public ulong effectiveWeight;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FWP_V4_ADDR_AND_MASK { public uint addr, mask; }

        [StructLayout(LayoutKind.Sequential)]
        private struct FWP_V6_ADDR_AND_MASK
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] addr;
            public byte prefixLength;
        }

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

        [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
        private static extern uint FwpmEngineOpen0(string? serverName, uint authnService, IntPtr authIdentity,
            ref FWPM_SESSION0 session, out IntPtr engine);
        [DllImport("fwpuclnt.dll")] private static extern uint FwpmEngineClose0(IntPtr engine);
        [DllImport("fwpuclnt.dll")] private static extern uint FwpmTransactionBegin0(IntPtr engine, uint flags);
        [DllImport("fwpuclnt.dll")] private static extern uint FwpmTransactionCommit0(IntPtr engine);
        [DllImport("fwpuclnt.dll")] private static extern uint FwpmSubLayerAdd0(IntPtr engine, ref FWPM_SUBLAYER0 subLayer, IntPtr sd);
        [DllImport("fwpuclnt.dll")] private static extern uint FwpmFilterAdd0(IntPtr engine, ref FWPM_FILTER0 filter, IntPtr sd, out ulong id);
        [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
        private static extern uint FwpmGetAppIdFromFileName0(string fileName, out IntPtr appId);
        [DllImport("fwpuclnt.dll")] private static extern void FwpmFreeMemory0(ref IntPtr p);
        [DllImport("fwpuclnt.dll")]
        private static extern uint FwpmNetEventSubscribe1(IntPtr engine, ref FWPM_NET_EVENT_SUBSCRIPTION0 subscription,
            NetEventCallback callback, IntPtr context, out IntPtr events);
        [DllImport("fwpuclnt.dll")] private static extern uint FwpmNetEventUnsubscribe0(IntPtr engine, IntPtr events);
    }
}
