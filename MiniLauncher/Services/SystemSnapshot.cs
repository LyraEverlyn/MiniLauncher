using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Read-only snapshots used by <see cref="EmergencyMode"/> to capture the trail before cleanup: files changed
    /// this session, the tail of the log, running processes, and live TCP connections. The file/log helpers are
    /// plain and unit-tested; the process/connection helpers use Windows APIs and run on the device.
    /// </summary>
    public static class SystemSnapshot
    {
        /// <summary>
        /// Files under <paramref name="roots"/> whose last-write time is at or after <paramref name="sinceUtc"/>.
        /// Only the given roots are walked (callers pass bounded subtrees, never the huge per-map folders).
        /// Returns "yyyy-MM-dd HH:mm:ss  &lt;path&gt;" lines, newest first.
        /// </summary>
        public static IReadOnlyList<string> ChangedFilesSince(IEnumerable<(string dir, bool recursive)> roots, DateTime sinceUtc)
        {
            var hits = new List<(DateTime when, string path)>();
            foreach (var (dir, recursive) in roots)
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                var opt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir, "*", opt); }
                catch { continue; }
                foreach (string f in files)
                {
                    DateTime w;
                    try { w = File.GetLastWriteTimeUtc(f); } catch { continue; }
                    if (w >= sinceUtc) hits.Add((w, f));
                }
            }
            return hits.OrderByDescending(h => h.when)
                       .Select(h => $"{h.when.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {h.path}")
                       .ToList();
        }

        /// <summary>The last <paramref name="count"/> lines of a text file (returns [] if it cannot be read).</summary>
        public static IReadOnlyList<string> TailLines(string path, int count)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(fs);
                var ring = new LinkedList<string>();
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    ring.AddLast(line);
                    if (ring.Count > count) ring.RemoveFirst();
                }
                return [.. ring];
            }
            catch { return []; }
        }

        /// <summary>Running processes as "name (pid)  path" lines; path is "(no access)" when it cannot be read.</summary>
        public static IReadOnlyList<string> RunningProcesses()
        {
            var list = new List<string>();
            foreach (var p in Process.GetProcesses())
            {
                string path;
                try { path = p.MainModule?.FileName ?? "(unknown)"; }
                catch { path = "(no access)"; }
                try { list.Add($"{p.ProcessName} ({p.Id})  {path}"); }
                catch { /* process exited mid-enumeration */ }
                finally { p.Dispose(); }
            }
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        /// <summary>
        /// Live TCP connections. When <paramref name="onlyPids"/> is non-empty, only connections owned by those
        /// PIDs are returned. Lines read "tcp &lt;local&gt; -&gt; &lt;remote&gt; state=&lt;n&gt; pid=&lt;id&gt; &lt;procname&gt;".
        /// </summary>
        public static IReadOnlyList<string> TcpConnections(IReadOnlyCollection<int> onlyPids)
        {
            var result = new List<string>();
            uint size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
            IntPtr table = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GetExtendedTcpTable(table, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0) != 0) return result;
                int count = Marshal.ReadInt32(table);
                IntPtr row = table + 4;
                int rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();
                for (int i = 0; i < count; i++)
                {
                    var r = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(row);
                    row += rowSize;
                    if (onlyPids.Count > 0 && !onlyPids.Contains((int)r.dwOwningPid)) continue;
                    string local = $"{new IPAddress(r.dwLocalAddr)}:{Port(r.dwLocalPort)}";
                    string remote = $"{new IPAddress(r.dwRemoteAddr)}:{Port(r.dwRemotePort)}";
                    result.Add($"tcp {local} -> {remote} state={r.state} pid={r.dwOwningPid} {ProcName((int)r.dwOwningPid)}");
                }
            }
            finally { Marshal.FreeHGlobal(table); }
            return result;
        }

        private static ushort Port(uint n) => (ushort)(((n & 0xFF) << 8) | ((n >> 8) & 0xFF));

        private static string ProcName(int pid)
        {
            try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
            catch { return "?"; }
        }

        private const uint AF_INET = 2;
        private const int TCP_TABLE_OWNER_PID_ALL = 5;

        [StructLayout(LayoutKind.Sequential)]
        private struct MIB_TCPROW_OWNER_PID
        {
            public uint state, dwLocalAddr, dwLocalPort, dwRemoteAddr, dwRemotePort, dwOwningPid;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref uint pdwSize, bool bOrder,
            uint ulAf, int tableClass, uint reserved);
    }
}
