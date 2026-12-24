using System.Net;
using System.Runtime.InteropServices;

namespace MiniLauncher.Services
{
    /// <summary>Reads Windows' table of IPv4 TCP connections, and can abort one of them.</summary>
    internal static class TcpTable
    {
        public const uint StateSynSent = 3;
        public const uint StateEstablished = 5;
        private const uint StateDeleteTcb = 12;

        /// <summary>One connection. Addresses and ports are in network byte order, as Windows reports them.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct Row
        {
            public uint State, LocalAddr, LocalPort, RemoteAddr, RemotePort, OwningPid;

            public readonly IPEndPoint Local => new(Address(LocalAddr), Port(LocalPort));
            public readonly IPEndPoint Remote => new(Address(RemoteAddr), Port(RemotePort));
        }

        /// <summary>Every current connection; empty when the table cannot be read.</summary>
        public static List<Row> Read()
        {
            var result = new List<Row>();
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
            if (size == 0) return result;
            IntPtr table = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(table, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0) != 0) return result;
                int count = Marshal.ReadInt32(table);
                int rowSize = Marshal.SizeOf<Row>();
                for (int i = 0; i < count; i++) result.Add(Marshal.PtrToStructure<Row>(table + 4 + i * rowSize));
                return result;
            }
            finally { Marshal.FreeHGlobal(table); }
        }

        /// <summary>Aborts a connection. Needs administrator rights. Returns the Windows error, 0 = success.</summary>
        public static uint Abort(Row connection)
        {
            var row = new MIB_TCPROW
            {
                dwState = StateDeleteTcb,
                dwLocalAddr = connection.LocalAddr,
                dwLocalPort = connection.LocalPort,
                dwRemoteAddr = connection.RemoteAddr,
                dwRemotePort = connection.RemotePort,
            };
            return SetTcpEntry(ref row);
        }

        /// <summary>An address field of the table as an <see cref="IPAddress"/>.</summary>
        public static IPAddress Address(uint networkOrder) => new(BitConverter.GetBytes(networkOrder));

        private static ushort Port(uint n) => (ushort)(((n & 0xFF) << 8) | ((n >> 8) & 0xFF));

        private const uint AF_INET = 2;
        private const int TCP_TABLE_OWNER_PID_ALL = 5;

        [StructLayout(LayoutKind.Sequential)]
        private struct MIB_TCPROW
        {
            public uint dwState, dwLocalAddr, dwLocalPort, dwRemoteAddr, dwRemotePort;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size,
            [MarshalAs(UnmanagedType.Bool)] bool order, uint af, int tableClass, uint reserved);

        [DllImport("iphlpapi.dll")]
        private static extern uint SetTcpEntry(ref MIB_TCPROW row);
    }
}
