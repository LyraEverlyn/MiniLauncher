using System.Buffers.Binary;
using System.Text;
using MiniLauncher.Services;

namespace MiniLauncher.Tests;

/// <summary>The memory of a game that has loaded the liblua.dll the guards were made for.</summary>
internal sealed class FakeLuaMemory : IGameMemory
{
    public const uint Base = 0x77940000, Site = Base + 0x41C8, Real = Base + 0x3320;
    private const int SlotSize = 128 * 1024; // as in loadguard.c
    private readonly Dictionary<uint, byte> _bytes = [];
    private uint _next = 0x00500000;
    public bool Loaded = true, Disposed;
    public List<uint> Allocated { get; } = [];
    public List<uint> Executable { get; } = [];
    public List<(uint Address, int Length)> Patches { get; } = [];

    public const uint EngineBase = 0x10000000, EngineSite = EngineBase + 0x1553D73;
    public bool EngineLoaded;

    public FakeLuaMemory()
    {
        Write(Site, [0xE8, 0x53, 0xF1, 0xFF, 0xFF]); // both as in the real files
        Write(EngineSite, [0xE8, 0xE8, 0xF8, 0xFF, 0xFF]);
    }
    public (uint Base, string Path)? FindModule(string fileName) =>
        Loaded && fileName == "liblua.dll" ? (Base, "liblua.dll")
        : EngineLoaded && fileName == "libSandBoxEngine.dll" ? (EngineBase, "libSandBoxEngine.dll") : null;
    public Action<uint, int>? AfterRead;
    public byte[] Read(uint address, int length)
    {
        byte[] data = [.. Enumerable.Range(0, length).Select(i => _bytes.GetValueOrDefault(address + (uint)i))];
        AfterRead?.Invoke(address, length);
        return data;
    }
    public void Write(uint address, ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++) _bytes[address + (uint)i] = data[i];
    }
    public void PatchCode(uint address, ReadOnlySpan<byte> data)
    {
        Assert.NotEmpty(Executable); // the call may only be redirected to finished code
        Patches.Add((address, data.Length));
        Write(address, data);
    }
    public uint Allocate(int length) { uint at = _next; _next += 0x400000; Allocated.Add(at); return at; }
    public void MakeExecutable(uint address, int length) => Executable.Add(address);
    public void Dispose() => Disposed = true;

    public uint CallTarget => Site + 5 + BinaryPrimitives.ReadUInt32LittleEndian(Read(Site + 1, 4));

    /// <summary>What the guard does in the game when it refuses something.</summary>
    public void Refuse(uint number, string text)
    {
        uint report = Allocated[0], slot = report + 12 + (number - 1) % 16 * SlotSize;
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        Write(slot + 8, bytes.AsSpan(0, Math.Min(bytes.Length, SlotSize - 8)));
        Write(slot + 4, BitConverter.GetBytes(bytes.Length));
        Write(slot, BitConverter.GetBytes(number));
        Write(report + 4, BitConverter.GetBytes(number));
    }
}
