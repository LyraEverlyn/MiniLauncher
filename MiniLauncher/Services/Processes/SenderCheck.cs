namespace MiniLauncher.Services
{
    /// <summary>
    /// Lets <see cref="RoomGuard"/> see who really sent a room command. The Mini ID a packet carries was written by the
    /// sending game and can be forged; this notes which connection each one came over. It changes and drops nothing.
    /// </summary>
    /// <remarks>
    /// Changes the game's memory, never its files: it adds the block built from native/roomguard/sendercheck.c and
    /// redirects the one call to UDPConnection::onProcessMsg (4 bytes) to it. Like the other guards it does not hide from
    /// the game's anti-cheat, so an account ban is possible.
    /// </remarks>
    public sealed class SenderCheck
    {
        public const string Module = "libSandBoxEngine.dll";

        // The one file the addresses below were read from. Any other build is left alone.
        public const string ModuleSha256 = "9115F2317227D9910E7B3B439B77FDB331A6B90463711EF61E6D5DAAF6451F75";
        public const uint CallSite = 0x1553D73; // "call UDPConnection::onProcessMsg" in UDPConnection::onTick
        public const uint OnProcessMsg = 0x1553660;
        private const uint SendersMarker = 0x5AFE0005, RealMarker = 0x5AFE0006;

        private readonly IGameMemory _memory;
        private readonly uint _site;
        private readonly byte[] _original, _patch;

        private SenderCheck(IGameMemory memory, uint site, byte[] original, byte[] patch) =>
            (_memory, _site, _original, _patch) = (memory, site, original, patch);

        /// <summary>
        /// Installs the check. Throws, having changed nothing the game runs, when this is not the exact file it was made
        /// for or its code has already been changed.
        /// </summary>
        /// <param name="senders">Where the block writes what it notes: <see cref="RoomGuard.Senders"/>.</param>
        public static SenderCheck Install(IGameMemory memory, uint moduleBase, string moduleHash, uint senders)
        {
            if (!string.Equals(moduleHash, ModuleSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"unknown {Module} version ({moduleHash})");
            uint site = moduleBase + CallSite;
            byte[] original = GameCode.Call(site, moduleBase + OnProcessMsg);
            if (!memory.Read(site, 5).AsSpan().SequenceEqual(original))
                throw new InvalidOperationException($"{Module} has already been changed by something else");

            byte[] block = GameCode.Asset("sendercheck.bin");
            GameCode.Replace(block, SendersMarker, senders);
            GameCode.Replace(block, RealMarker, moduleBase + OnProcessMsg);
            uint code = memory.Allocate(block.Length);
            memory.Write(code, block);
            memory.MakeExecutable(code, block.Length);

            var check = new SenderCheck(memory, site, original, GameCode.Call(site, code));
            check.Set(on: true);
            return check;
        }

        /// <summary>Whether the game's packets go through the check. Off puts the game's own call back.</summary>
        public bool On { get; private set; }

        public void Set(bool on)
        {
            if (on == On) return;
            _memory.PatchCode(_site + 1, (on ? _patch : _original).AsSpan(1));
            On = on;
        }

        /// <summary>False when something in the game has undone or replaced the change.</summary>
        public bool IsInPlace() => _memory.Read(_site, 5).AsSpan().SequenceEqual(On ? _patch : _original);
    }
}
