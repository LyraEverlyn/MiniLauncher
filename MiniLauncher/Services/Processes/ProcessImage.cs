using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MiniLauncher.Services
{
    /// <summary>Finds which program file a process runs, using the least access Windows allows for it.</summary>
    internal static class ProcessImage
    {
        public const uint QueryLimitedInformation = 0x1000;

        /// <summary>The program's full path, or null when it cannot be read.</summary>
        public static string? PathOf(uint pid)
        {
            using var process = Open(QueryLimitedInformation, false, pid);
            return process.IsInvalid ? null : PathOf(process);
        }

        public static string? PathOf(SafeProcessHandle process)
        {
            var buffer = new StringBuilder(32768);
            uint length = (uint)buffer.Capacity;
            return QueryFullProcessImageNameW(process, 0, buffer, ref length) ? buffer.ToString() : null;
        }

        [DllImport("kernel32.dll", EntryPoint = "OpenProcess", SetLastError = true)]
        public static extern SafeProcessHandle Open(uint access,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags,
            StringBuilder path, ref uint size);
    }
}
