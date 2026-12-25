using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MiniLauncher.Services
{
    /// <summary>One piece of text the guard refused to run.</summary>
    /// <param name="Bytes">The text exactly as the game had it; the guard keeps the first 128 KB.</param>
    /// <param name="Length">Its full length in bytes.</param>
    public sealed partial record RefusedCode(byte[] Bytes, int Length)
    {
        public string Text { get; } = Encoding.UTF8.GetString(Bytes);

        /// <summary>
        /// Looks like version2.lua, the game's own list of fixes for older versions, which is code and so is refused
        /// at every start. Anyone can imitate this, so it may change how loudly a refusal is reported, nothing else.
        /// </summary>
        public bool LooksLikeOfficialFixes => Text.Contains("_file_desc_ = \"version2");

        /// <summary>
        /// Looks like start_announcement.lua carrying code, but not the approved copy, which is not refused: the
        /// publisher changed it, or someone imitates it. Only changes the wording of the report.
        /// </summary>
        public bool LooksLikeGameFix => Text.Contains("startnotice=setmetatable(");

        /// <summary>
        /// The bare word a server answered instead of data, such as "fail" or "error:auth_fail", or null when this is
        /// anything else. Lua can read "fail" as the name of a variable, so the guard refuses it as code, but a name
        /// alone cannot call or change anything.
        /// </summary>
        public string? ServerReply => Length <= 100 && BareWord().Match(Text) is { Success: true } match ? match.Groups["reply"].Value : null;

        // The two wrappers are the ones loadguard.c knows.
        [GeneratedRegex(@"\A(do local ret ?=\s*(?<reply>\w+(:\w+)*)\s+return ret end|return (?<reply>\w+(:\w+)*))\s*\z")]
        private static partial Regex BareWord();
    }

    /// <summary>
    /// Closes the game's safe_string2table hole in one running game process. The game reads tables sent by other
    /// players by running them as Lua code; this sends the text through a check that lets only plain data past.
    /// </summary>
    /// <remarks>
    /// Changes the game's memory, never its files: it adds the block built from native/loadguard/loadguard.c, and
    /// redirects the one call Lua's loadstring makes to luaL_loadbuffer (4 bytes) to it. Everything is gone when the game
    /// exits. It does not hide from the game's anti-cheat, so an account ban is possible.
    /// </remarks>
    public sealed class LoadGuard
    {
        public const string Module = "liblua.dll";

        // The one liblua.dll the addresses below were read from. Any other build is left alone.
        public const string ModuleSha256 = "F2837E3DA5BE1A0E689851EDC3C88C6689FE5F28FF74C36F0630E1F84CE0E7E7";
        private const uint CallSite = 0x41C8; // "call luaL_loadbuffer" in loadstring
        private const uint LoadBuffer = 0x3320;

        // Must match struct report in loadguard.c.
        private const uint LoadBufferMarker = 0x5AFE0001, ReportMarker = 0x5AFE0002, KnownMarker = 0x5AFE0003;
        private const int Slots = 16, SlotSize = 128 * 1024, SlotHeader = 8, HeaderSize = 12;
        public const int ReportSize = HeaderSize + Slots * SlotSize;

        private readonly IGameMemory _memory;
        private readonly uint _site;
        private readonly uint _report;
        private readonly byte[] _patch;
        private uint _seen;

        private LoadGuard(IGameMemory memory, uint site, uint report, byte[] patch) =>
            (_memory, _site, _report, _patch) = (memory, site, report, patch);

        /// <summary>
        /// Installs the guard. Throws, having changed nothing the game runs, when this is not the exact liblua.dll it
        /// was made for or its code has already been changed.
        /// </summary>
        /// <param name="moduleBase">Where liblua.dll is loaded.</param>
        /// <param name="moduleHash">SHA-256 of the file it was loaded from.</param>
        /// <param name="allowGameFix">Lets the approved copy of the game's own fix run (Assets\start_announcement.bin).</param>
        public static LoadGuard Install(IGameMemory memory, uint moduleBase, string moduleHash, bool allowGameFix)
        {
            if (!string.Equals(moduleHash, ModuleSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"unknown {Module} version ({moduleHash})");
            uint site = moduleBase + CallSite, target = moduleBase + LoadBuffer;
            if (!memory.Read(site, 5).AsSpan().SequenceEqual(Call(site, target)))
                throw new InvalidOperationException($"loadstring in {Module} has already been changed by something else");

            byte[] block = Asset("loadguard.bin");
            uint report = memory.Allocate(ReportSize);
            Replace(block, LoadBufferMarker, target);
            Replace(block, ReportMarker, report);
            byte[] fix = allowGameFix ? Asset("start_announcement.bin") : [];
            uint known = memory.Allocate(4 + fix.Length);
            memory.Write(known, [.. BitConverter.GetBytes(fix.Length), .. fix]);
            Replace(block, KnownMarker, known);
            uint code = memory.Allocate(block.Length);
            memory.Write(code, block);
            memory.MakeExecutable(code, block.Length);

            // Last, once everything it leads to is in place.
            byte[] patch = Call(site, code);
            memory.PatchCode(site + 1, patch.AsSpan(1));
            return new LoadGuard(memory, site, report, patch);
        }

        /// <summary>False when something in the game has undone or replaced the change.</summary>
        public bool IsInPlace() => _memory.Read(_site, 5).AsSpan().SequenceEqual(_patch);

        /// <summary>How many received texts have been checked so far.</summary>
        public int Checked => BinaryPrimitives.ReadInt32LittleEndian(_memory.Read(_report, 4));

        /// <summary>How often the game's own fix was let through.</summary>
        public int GameFixes => BinaryPrimitives.ReadInt32LittleEndian(_memory.Read(_report + 8, 4));

        /// <summary>What has been refused since the last call. Only the latest 16 are kept in the game.</summary>
        public IReadOnlyList<RefusedCode> TakeRefused()
        {
            uint total = BinaryPrimitives.ReadUInt32LittleEndian(_memory.Read(_report + 4, 4));
            var result = new List<RefusedCode>();
            if (total - _seen > Slots) _seen = total - Slots;
            while (_seen < total)
            {
                uint slot = _report + HeaderSize + _seen % Slots * SlotSize;
                byte[] header = _memory.Read(slot, SlotHeader);
                // The game fills the slot after counting it and writes its number last: not there yet, so ask next time.
                uint number = BinaryPrimitives.ReadUInt32LittleEndian(header);
                if (number < _seen + 1) break;
                _seen++;
                if (number != _seen) continue; // already overwritten by a newer one
                int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
                byte[] text = _memory.Read(slot + SlotHeader, Math.Clamp(length, 0, SlotSize - SlotHeader));
                // The game may have started on a newer one while this was being read.
                if (!_memory.Read(slot, SlotHeader).AsSpan().SequenceEqual(header)) continue;
                result.Add(new RefusedCode(text, length));
            }
            return result;
        }

        public static string HashOf(string path)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(file));
        }

        private static byte[] Call(uint from, uint to)
        {
            var call = new byte[5];
            call[0] = 0xE8;
            BinaryPrimitives.WriteUInt32LittleEndian(call.AsSpan(1), unchecked(to - (from + 5)));
            return call;
        }

        private static byte[] Asset(string name)
        {
            using var stream = typeof(LoadGuard).Assembly.GetManifestResourceStream(name)!;
            var block = new byte[stream.Length];
            stream.ReadExactly(block);
            return block;
        }

        private static void Replace(byte[] block, uint marker, uint value)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, marker);
            int at = block.AsSpan().IndexOf(bytes);
            if (at < 0 || block.AsSpan(at + 1).IndexOf(bytes) >= 0)
                throw new InvalidOperationException("loadguard.bin is damaged");
            BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(at), value);
        }
    }
}
