namespace MiniLauncher.Services
{
    /// <summary>The memory of one running 32-bit process. Every method throws when Windows refuses.</summary>
    public interface IGameMemory : IDisposable
    {
        /// <summary>Where a module is loaded and which file it came from, or null while it is not loaded.</summary>
        (uint Base, string Path)? FindModule(string fileName);
        byte[] Read(uint address, int length);
        void Write(uint address, ReadOnlySpan<byte> data);
        /// <summary>Overwrites bytes in a loaded module's code and puts its page protection back.</summary>
        void PatchCode(uint address, ReadOnlySpan<byte> data);
        /// <summary>New zeroed memory the process can read and write, but not run.</summary>
        uint Allocate(int length);
        /// <summary>Makes allocated memory runnable, and no longer writable.</summary>
        void MakeExecutable(uint address, int length);
    }
}
