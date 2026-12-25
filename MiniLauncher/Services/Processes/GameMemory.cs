using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MiniLauncher.Services
{
    /// <inheritdoc cref="IGameMemory"/>
    public sealed class GameMemory : IGameMemory
    {
        private readonly SafeProcessHandle _process;

        public GameMemory(uint pid)
        {
            _process = ProcessImage.Open(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE |
                PROCESS_QUERY_INFORMATION, false, pid);
            if (_process.IsInvalid) throw new Win32Exception();
        }

        public (uint Base, string Path)? FindModule(string fileName)
        {
            var modules = new IntPtr[1024];
            // Fails while Windows is still setting the process up; the caller asks again.
            if (!EnumProcessModulesEx(_process, modules, (uint)(modules.Length * IntPtr.Size), out uint needed,
                    LIST_MODULES_32BIT))
                return null;
            var path = new StringBuilder(32768);
            foreach (IntPtr module in modules.Take((int)(needed / IntPtr.Size)))
            {
                if (GetModuleFileNameExW(_process, module, path, (uint)path.Capacity) == 0) continue;
                if (string.Equals(Path.GetFileName(path.ToString()), fileName, StringComparison.OrdinalIgnoreCase))
                    return ((uint)module.ToInt64(), path.ToString());
            }
            return null;
        }

        public byte[] Read(uint address, int length)
        {
            var data = new byte[length];
            if (!ReadProcessMemory(_process, (IntPtr)address, data, (nuint)length, out nuint read) || read != (nuint)length)
                throw new Win32Exception();
            return data;
        }

        public void Write(uint address, ReadOnlySpan<byte> data)
        {
            if (!WriteProcessMemory(_process, (IntPtr)address, data.ToArray(), (nuint)data.Length, out nuint written) ||
                written != (nuint)data.Length)
                throw new Win32Exception();
        }

        public void PatchCode(uint address, ReadOnlySpan<byte> data)
        {
            uint old = Protect(address, data.Length, PAGE_EXECUTE_READWRITE);
            try { Write(address, data); }
            finally { Protect(address, data.Length, old); }
            FlushInstructionCache(_process, (IntPtr)address, (nuint)data.Length);
        }

        public uint Allocate(int length)
        {
            IntPtr address = VirtualAllocEx(_process, IntPtr.Zero, (nuint)length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (address == IntPtr.Zero) throw new Win32Exception();
            return (uint)address.ToInt64();
        }

        public void MakeExecutable(uint address, int length)
        {
            Protect(address, length, PAGE_EXECUTE_READ);
            FlushInstructionCache(_process, (IntPtr)address, (nuint)length);
        }

        private uint Protect(uint address, int length, uint protection)
        {
            if (!VirtualProtectEx(_process, (IntPtr)address, (nuint)length, protection, out uint old))
                throw new Win32Exception();
            return old;
        }

        public void Dispose() => _process.Dispose();

        private const uint PROCESS_VM_OPERATION = 0x0008;
        private const uint PROCESS_VM_READ = 0x0010;
        private const uint PROCESS_VM_WRITE = 0x0020;
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;
        private const uint LIST_MODULES_32BIT = 0x01;
        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_RESERVE = 0x2000;
        private const uint PAGE_READWRITE = 0x04;
        private const uint PAGE_EXECUTE_READ = 0x20;
        private const uint PAGE_EXECUTE_READWRITE = 0x40;

        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumProcessModulesEx(SafeProcessHandle process, [Out] IntPtr[] modules, uint size,
            out uint needed, uint filter);

        [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetModuleFileNameExW(SafeProcessHandle process, IntPtr module, StringBuilder path, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ReadProcessMemory(SafeProcessHandle process, IntPtr address, [Out] byte[] buffer,
            nuint size, out nuint read);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WriteProcessMemory(SafeProcessHandle process, IntPtr address, byte[] buffer,
            nuint size, out nuint written);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAllocEx(SafeProcessHandle process, IntPtr address, nuint size, uint type, uint protection);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualProtectEx(SafeProcessHandle process, IntPtr address, nuint size,
            uint protection, out uint old);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FlushInstructionCache(SafeProcessHandle process, IntPtr address, nuint size);
    }
}
