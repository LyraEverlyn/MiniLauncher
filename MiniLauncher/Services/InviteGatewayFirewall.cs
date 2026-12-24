using System.ComponentModel;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;

namespace MiniLauncher.Services
{
    /// <summary>
    /// A small Windows Filtering Platform firewall that blocks the game's own executables from reaching a fixed
    /// set of REMOTE TCP ports — the team-invite / friend push gateway (19701/19702) and its allocator (19601).
    /// Nothing else on the machine is affected, and no other port of the game is touched.
    ///
    /// This is the backup to <see cref="GameProxy"/>'s "/minilb/" path block: the game fetches the gateway
    /// address over HTTP (which the proxy can refuse) and then opens a RAW socket straight to that gateway, which
    /// the proxy never sees. This catches that raw socket by port. It is independent of the strict firewall: it
    /// adds ONLY block filters (no permit), in its own dynamic session and sublayer, so it never interacts with
    /// the strict/emergency firewall and never opens anything up.
    /// </summary>
    /// <remarks>
    /// The session is dynamic, so Windows deletes every filter when this process exits or is killed — the port
    /// can never be left blocked after the launcher is gone. The launcher runs elevated, so this can run
    /// in-process (like the emergency firewall) with no helper. The gateway host:port is server-supplied and can
    /// change, so this is a backup, not the primary control; the proxy path match is the main defence.
    /// </remarks>
    public sealed class InviteGatewayFirewall : IDisposable
    {
        private static readonly Guid LayerConnectV4 = new("c38d57d1-05a7-4c33-904f-7fbceee60e82");
        private static readonly Guid LayerConnectV6 = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
        private static readonly Guid ConditionAppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971");
        // FWPM_CONDITION_IP_REMOTE_PORT. Verified against the real GUID in the Windows WFP DLLs
        // (bfe.dll/fwpuclnt.dll/mpssvc.dll) — an earlier value was wrong and the filter silently failed to load.
        private static readonly Guid ConditionRemotePort = new("c35a604d-d22b-4e1a-91b4-68f674ee674b");

        private readonly Guid _sublayer = Guid.NewGuid();
        private readonly List<IntPtr> _appIds = [];
        private IntPtr _engine;

        /// <summary>Ports blocked by default when the invite channel is being refused.</summary>
        public static readonly int[] DefaultPorts = { 19601, 19701, 19702 };

        /// <summary>
        /// Start the port block, or return null (with a logged reason) if it cannot be set up — the launcher's
        /// other defences still apply, so a failure here must never stop the game from launching.
        /// </summary>
        public static InviteGatewayFirewall? TryStart(IReadOnlyCollection<string> executables,
            IReadOnlyCollection<int> ports, Action<string> log)
        {
            try
            {
                var fw = new InviteGatewayFirewall(executables, ports);
                log($"Invite-gateway port block ON (WFP): refusing game TCP to ports {string.Join(", ", ports)}");
                return fw;
            }
            catch (Exception ex)
            {
                log($"Invite-gateway port block could NOT be set up ({ex.Message}) — relying on the proxy path block");
                return null;
            }
        }

        private InviteGatewayFirewall(IReadOnlyCollection<string> executables, IReadOnlyCollection<int> ports)
        {
            if (executables.Count == 0) throw new ArgumentException("No game executables.", nameof(executables));
            if (ports.Count == 0) throw new ArgumentException("No ports to block.", nameof(ports));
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
                AddSublayer();
                foreach (Guid layer in new[] { LayerConnectV4, LayerConnectV6 })
                    AddPortBlock(layer, ports);
                Check(FwpmTransactionCommit0(_engine));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void AddSublayer()
        {
            IntPtr name = Marshal.StringToHGlobalUni("MiniLauncher invite-gateway block");
            try
            {
                var sublayer = new FWPM_SUBLAYER0 { subLayerKey = _sublayer, name = name, weight = 0xFFFF };
                Check(FwpmSubLayerAdd0(_engine, ref sublayer, IntPtr.Zero));
            }
            finally { Marshal.FreeHGlobal(name); }
        }

        // One block filter: (any game executable) AND (any of the listed remote ports). Conditions on the same
        // field are ORed, different fields ANDed, so the app-id conditions OR together and the port conditions OR
        // together, and the two groups AND. A UINT16 condition carries its value inline in the union, so — unlike
        // the address-mask conditions — no separate allocation is needed for it.
        private void AddPortBlock(Guid layer, IReadOnlyCollection<int> ports)
        {
            var allocations = new List<IntPtr>();
            try
            {
                var conditions = new List<FWPM_FILTER_CONDITION0>();
                foreach (IntPtr appId in _appIds)
                    conditions.Add(new() { fieldKey = ConditionAppId, valueType = FWP_BYTE_BLOB_TYPE, value = appId });
                foreach (int port in ports)
                    conditions.Add(new()
                    {
                        fieldKey = ConditionRemotePort,
                        valueType = FWP_UINT16,
                        value = (IntPtr)(ushort)port, // inline value in the condition union
                    });

                int size = Marshal.SizeOf<FWPM_FILTER_CONDITION0>();
                IntPtr array = Marshal.AllocHGlobal(size * conditions.Count);
                allocations.Add(array);
                for (int i = 0; i < conditions.Count; i++) Marshal.StructureToPtr(conditions[i], array + i * size, false);
                IntPtr name = Marshal.StringToHGlobalUni("MiniLauncher: block invite gateway port");
                allocations.Add(name);

                var filter = new FWPM_FILTER0
                {
                    name = name,
                    layerKey = layer,
                    subLayerKey = _sublayer,
                    weightType = FWP_UINT8,
                    weight = 1u,
                    numFilterConditions = (uint)conditions.Count,
                    filterCondition = array,
                    actionType = FWP_ACTION_BLOCK,
                };
                Check(FwpmFilterAdd0(_engine, ref filter, IntPtr.Zero, out _));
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
        private const uint FWP_ACTION_BLOCK = 0x1001;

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
