using System.Buffers.Binary;

namespace MiniLauncher.Services
{
    /// <summary>Helpers for the machine code the launcher puts into the game (see <see cref="LoadGuard"/>).</summary>
    internal static class GameCode
    {
        /// <summary>The 5 bytes of a call instruction at one address to another.</summary>
        public static byte[] Call(uint from, uint to)
        {
            var call = new byte[5];
            call[0] = 0xE8;
            BinaryPrimitives.WriteUInt32LittleEndian(call.AsSpan(1), unchecked(to - (from + 5)));
            return call;
        }

        public static byte[] Asset(string name)
        {
            using var stream = typeof(GameCode).Assembly.GetManifestResourceStream(name)!;
            var block = new byte[stream.Length];
            stream.ReadExactly(block);
            return block;
        }

        /// <summary>Puts a real address where the block has a marker. The marker must be there exactly once.</summary>
        public static void Replace(byte[] block, uint marker, uint value)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, marker);
            int at = block.AsSpan().IndexOf(bytes);
            if (at < 0 || block.AsSpan(at + 1).IndexOf(bytes) >= 0)
                throw new InvalidOperationException("a guard block is damaged");
            BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(at), value);
        }
    }
}
