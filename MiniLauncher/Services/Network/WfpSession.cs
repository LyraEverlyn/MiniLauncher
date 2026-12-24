using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MiniLauncher.Services
{
    /// <summary>
    /// One set of Windows Filtering Platform filters on the game's own executables. No other program on the machine
    /// is affected. <see cref="GameFirewall"/> and <see cref="InviteGatewayFirewall"/> choose the rules; this talks
    /// to Windows. Needs administrator rights.
    /// </summary>
    /// <remarks>
    /// The session is dynamic: Windows itself deletes every filter when it closes, including when this process
    /// crashes or is killed. The network can therefore never be left blocked.
    /// </remarks>
    internal sealed class WfpSession : IDisposable
    {
        public static readonly Guid LayerConnectV4 = new("c38d57d1-05a7-4c33-904f-7fbceee60e82");
        public static readonly Guid LayerConnectV6 = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
        public static readonly Guid LayerAcceptV4 = new("e1cd9fe7-f4b5-4273-96c0-592e487b8650");
        public static readonly Guid LayerAcceptV6 = new("a3b42c97-9f04-4672-b87e-cee9c483257f");
        private static readonly Guid ConditionAppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971");
        private static readonly Guid ConditionRemoteAddress = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045");
        // FWPM_CONDITION_IP_REMOTE_PORT. Verified against the real GUID in the Windows WFP DLLs
        // (bfe.dll/fwpuclnt.dll/mpssvc.dll) — an earlier value was wrong and the filter silently failed to load.
        private static readonly Guid ConditionRemotePort = new("c35a604d-d22b-4e1a-91b4-68f674ee674b");

        private readonly Guid _sublayer = Guid.NewGuid();
        private readonly List<IntPtr> _appIds = [];
        private IntPtr _engine;

        /// <summary>The engine handle, for the event subscription.</summary>
        public IntPtr Engine => _engine;

        /// <param name="executables">Full paths of the programs every filter applies to.</param>
        /// <param name="sublayerName">The name Windows shows for this set of filters.</param>
        /// <param name="addFilters">Adds the filters. Either every one of them ends up in place or none does.</param>
        public WfpSession(IReadOnlyCollection<string> executables, string sublayerName, Action<WfpSession> addFilters)
        {
            // A filter with no program condition would apply to the whole machine.
            if (executables.Count == 0) throw new ArgumentException("No game executables.", nameof(executables));
            try
            {
                var session = new FWPM_SESSION0 { flags = FWPM_SESSION_FLAG_DYNAMIC, txnWaitTimeoutInMSec = 5000 };
                Check(FwpmEngineOpen0(null, RPC_C_AUTHN_WINNT, IntPtr.Zero, ref session, out _engine));
                foreach (string path in executables)
                {
                    Check(FwpmGetAppIdFromFileName0(path, out IntPtr appId));
                    _appIds.Add(appId);
                }

                Check(FwpmTransactionBegin0(_engine, 0));
                AddSublayer(sublayerName);
                addFilters(this);
                Check(FwpmTransactionCommit0(_engine));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void AddSublayer(string text)
        {
            IntPtr name = Marshal.StringToHGlobalUni(text);
            try
            {
                var sublayer = new FWPM_SUBLAYER0 { subLayerKey = _sublayer, name = name, weight = 0xFFFF };
                Check(FwpmSubLayerAdd0(_engine, ref sublayer, IntPtr.Zero));
            }
            finally { Marshal.FreeHGlobal(name); }
        }

        /// <summary>
        /// Adds one filter and returns its id. Conditions on the same field are ORed and different fields are ANDed,
        /// so it reads as "(any game executable) and (any listed address) and (any listed port)".
        /// </summary>
        public ulong AddFilter(Guid layer, string text, bool permit, IReadOnlyCollection<IpRange>? v4 = null,
            byte[]? v6 = null, IReadOnlyCollection<int>? ports = null)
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
                if (v6 != null)
                    conditions.Add(new()
                    {
                        fieldKey = ConditionRemoteAddress,
                        valueType = FWP_V6_ADDR_MASK,
                        value = Alloc(new FWP_V6_ADDR_AND_MASK { addr = v6, prefixLength = 128 }),
                    });
                foreach (int port in ports ?? [])
                    conditions.Add(new()
                    {
                        fieldKey = ConditionRemotePort,
                        valueType = FWP_UINT16,
                        value = (IntPtr)(ushort)port, // a UINT16 is stored inline, so it needs no allocation
                    });
                // Without an address condition a permit would open everything, so refuse to build one.
                if (permit && conditions.Count == _appIds.Count)
                    throw new ArgumentException("The list of permitted addresses is empty.");

                int size = Marshal.SizeOf<FWPM_FILTER_CONDITION0>();
                IntPtr array = Marshal.AllocHGlobal(size * conditions.Count);
                allocations.Add(array);
                for (int i = 0; i < conditions.Count; i++) Marshal.StructureToPtr(conditions[i], array + i * size, false);
                IntPtr name = Marshal.StringToHGlobalUni(text);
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
                return id;
            }
            finally { foreach (IntPtr p in allocations) Marshal.FreeHGlobal(p); }
        }

        public void Dispose()
        {
            if (_engine != IntPtr.Zero)
            {
                FwpmEngineClose0(_engine); // removes the filters, and rolls back an unfinished transaction
                _engine = IntPtr.Zero;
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
        private const uint FWP_UINT16 = 2;
        private const uint FWP_BYTE_BLOB_TYPE = 12;
        private const uint FWP_V4_ADDR_MASK = 0x100;
        private const uint FWP_V6_ADDR_MASK = 0x101;
        private const uint FWP_ACTION_BLOCK = 0x1001;
        private const uint FWP_ACTION_PERMIT = 0x1002;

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
    }
}
