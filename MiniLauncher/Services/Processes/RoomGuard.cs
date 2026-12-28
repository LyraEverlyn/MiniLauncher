using System.Buffers.Binary;
using System.Text;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Filters what other players can make one running game do: commands to this player's room, forged kicks, and floods
    /// of notices. The filters are native/roomguard/roomguard.lua, which runs in the game's own Lua.
    /// </summary>
    /// <remarks>
    /// Changes the game's memory, never its files, at the same single call as <see cref="LoadGuard"/>. The script also
    /// replaces up to four of the game's Lua functions. Neither hides from the game's anti-cheat, so an account ban is
    /// possible.
    /// </remarks>
    public sealed class RoomGuard
    {
        private const uint RoomMarker = 0x5AFE0004;

        // Must match struct room in roomguard.c. First the functions it calls, by their place in liblua.dll.
        private static readonly uint[] Functions =
        [
            LoadGuard.LoadBuffer,
            0x17F0, // lua_gettop
            0x11A0, // lua_checkstack
            0x1BD0, // lua_pushcclosure
            0x2750, // lua_vpcall
            0x2470, // lua_toboolean
            0x2330, // lua_settop
            0x2520, // lua_tolstring
            0x1CB0, // lua_pushinteger
            0x24D0, // lua_tointeger
        ];
        private const int SendersOffset = 40, ScriptOffset = 44, FlagsOffset = 52, TotalOffset = 68, NameOffset = 72, HeaderSize = 88;
        private const int Slots = 64, SlotSize = 256, SlotHeader = 8;
        private const int SendersSize = 14084; // struct senders in senders.h
        private const int RoomSize = HeaderSize + Slots * SlotSize;

        private readonly IGameMemory _memory;
        private readonly uint _room;
        private uint? _site;
        private byte[] _patch = [];
        private uint _flags;
        private uint _seen;

        private RoomGuard(IGameMemory memory, uint room, uint entry, uint senders, uint flags) =>
            (_memory, _room, Entry, Senders, _flags) = (memory, room, entry, senders, flags);

        /// <summary>Where the block starts. It takes the arguments of luaL_loadbuffer and passes them on.</summary>
        public uint Entry { get; }

        /// <summary>Where the script looks up who really sent a command. Empty until <see cref="SenderCheck"/> fills it.</summary>
        public uint Senders { get; }

        /// <summary>
        /// Puts the block into the game's memory. Nothing calls it yet: give <see cref="Entry"/> to
        /// <see cref="LoadGuard.Install"/>, or call <see cref="Redirect"/> when that guard is off.
        /// </summary>
        public static RoomGuard Place(IGameMemory memory, uint moduleBase, string moduleHash, RoomFilters filters,
            int kickAfter = 0)
        {
            LoadGuard.CheckVersion(moduleHash);
            LoadGuard.UnchangedCallSite(memory, moduleBase);

            byte[] script = GameCode.Asset("roomguard.lua");
            uint scriptAt = memory.Allocate(script.Length);
            memory.Write(scriptAt, script);

            var header = new byte[HeaderSize];
            for (int i = 0; i < Functions.Length; i++) Put(header, i * 4, moduleBase + Functions[i]);
            uint senders = memory.Allocate(SendersSize);
            Put(header, SendersOffset, senders);
            Put(header, ScriptOffset, scriptAt);
            Put(header, ScriptOffset + 4, (uint)script.Length);
            Put(header, FlagsOffset, Flags(filters, kickAfter));
            "=MiniLauncher"u8.CopyTo(header.AsSpan(NameOffset)); // the script's name in the game's error messages
            uint room = memory.Allocate(RoomSize);
            memory.Write(room, header);

            byte[] block = GameCode.Asset("roomguard.bin");
            GameCode.Replace(block, RoomMarker, room);
            uint code = memory.Allocate(block.Length);
            memory.Write(code, block);
            memory.MakeExecutable(code, block.Length);
            return new RoomGuard(memory, room, code, senders, Flags(filters, kickAfter));
        }

        // The filters in the low byte, above them how many refused commands in ten seconds get a player kicked.
        private static uint Flags(RoomFilters filters, int kickAfter)
        {
            if (!filters.HasFlag(RoomFilters.Commands)) filters &= ~RoomFilters.AutoKick;
            return (uint)filters | (filters.HasFlag(RoomFilters.AutoKick) ? (uint)Math.Clamp(kickAfter, 1, 1000) << 8 : 0);
        }

        /// <summary>Makes loadstring call the block directly.</summary>
        public void Redirect(uint moduleBase)
        {
            uint site = LoadGuard.UnchangedCallSite(_memory, moduleBase);
            _patch = GameCode.Call(site, Entry);
            _memory.PatchCode(site + 1, _patch.AsSpan(1));
            _site = site;
        }

        /// <summary>False when something in the game has undone <see cref="Redirect"/>.</summary>
        public bool IsInPlace() => _site is not { } site || _memory.Read(site, 5).AsSpan().SequenceEqual(_patch);

        /// <summary>
        /// Turns filters on or off while the game runs. With none on, the game gets its own functions back within a second.
        /// </summary>
        public void SetFilters(RoomFilters filters, int kickAfter = 0)
        {
            uint flags = Flags(filters, kickAfter);
            if (flags == _flags) return;
            _memory.Write(_room + FlagsOffset, BitConverter.GetBytes(flags));
            _flags = flags;
        }

        /// <summary>What the filters have reported since the last call. Only the latest 64 lines are kept in the game.</summary>
        public IReadOnlyList<RoomEvent> TakeEvents()
        {
            uint total = BinaryPrimitives.ReadUInt32LittleEndian(_memory.Read(_room + TotalOffset, 4));
            var result = new List<RoomEvent>();
            if (total - _seen > Slots) _seen = total - Slots;
            while (_seen < total)
            {
                uint at = _room + HeaderSize + _seen % Slots * SlotSize;
                byte[] slot = _memory.Read(at, SlotSize);
                // The game writes the number last: not there yet, so ask next time.
                uint number = BinaryPrimitives.ReadUInt32LittleEndian(slot);
                if (number < _seen + 1) break;
                _seen++;
                if (number != _seen || !_memory.Read(at, 4).AsSpan().SequenceEqual(slot.AsSpan(0, 4))) continue; // overwritten
                int length = Math.Clamp(BinaryPrimitives.ReadInt32LittleEndian(slot.AsSpan(4)), 0, SlotSize - SlotHeader);
                if (Parse(Encoding.UTF8.GetString(slot, SlotHeader, length)) is { } line) result.Add(line);
            }
            return result;
        }

        private static RoomEvent? Parse(string line)
        {
            // Some of it comes from other players, and must not be able to add lines to the log.
            string[] parts = [.. line.Split('\t').Select(p => new string([.. p.Select(c => char.IsControl(c) ? ' ' : c)]))];
            return parts.Length == 4 && int.TryParse(parts[3], out int count)
                ? new RoomEvent(parts[0], parts[1], parts[2], count) : null;
        }

        private static void Put(byte[] header, int offset, uint value) =>
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(offset), value);
    }
}
