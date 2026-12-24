using System.Buffers.Binary;
using System.Text;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Reads the server name (SNI) out of the first bytes a TLS client sends. That name travels unencrypted, so no
    /// certificate and no decryption is involved. With Encrypted Client Hello only the outer, public name is seen.
    /// </summary>
    public static class TlsClientHello
    {
        /// <summary>Longest greeting examined; a browser's is under 2 KB.</summary>
        public const int MaxLength = 16384 + 5;

        /// <summary>
        /// Returns false while more bytes are needed. Returns true once the answer is known, with
        /// <paramref name="serverName"/> null when this is not a TLS greeting or it names no server.
        /// </summary>
        public static bool TryRead(ReadOnlySpan<byte> data, out string? serverName)
        {
            serverName = null;
            if (data.Length == 0) return false;
            if (data[0] != 0x16) return true; // not a TLS handshake record

            // The greeting may be split over several records; join their contents first.
            var hello = new List<byte>(data.Length);
            int needed = int.MaxValue;
            while (hello.Count < needed)
            {
                if (data.Length < 5) return false;
                if (data[0] != 0x16) return true;
                int size = BinaryPrimitives.ReadUInt16BigEndian(data[3..]);
                if (size == 0) return true;
                int available = Math.Min(size, data.Length - 5);
                hello.AddRange(data.Slice(5, available));
                if (hello.Count >= 1 && hello[0] != 1) return true; // not a ClientHello
                if (hello.Count >= 4) needed = 4 + (hello[1] << 16 | hello[2] << 8 | hello[3]);
                if (hello.Count >= needed) break;
                if (available < size) return false;
                data = data[(5 + size)..];
            }

            serverName = ServerName(hello.ToArray().AsSpan(4, needed - 4));
            return true;
        }

        private static string? ServerName(ReadOnlySpan<byte> body)
        {
            try
            {
                body = body[34..];                                                      // version, random
                body = body[(1 + body[0])..];                                           // session id
                body = body[(2 + BinaryPrimitives.ReadUInt16BigEndian(body))..];        // cipher suites
                body = body[(1 + body[0])..];                                           // compression methods
                if (body.Length < 2) return null;                                       // no extensions
                body = body.Slice(2, BinaryPrimitives.ReadUInt16BigEndian(body));
                while (body.Length >= 4)
                {
                    int type = BinaryPrimitives.ReadUInt16BigEndian(body);
                    var value = body.Slice(4, BinaryPrimitives.ReadUInt16BigEndian(body[2..]));
                    if (type == 0) // server_name: list length (2), entry type (1), name length (2), name
                        return value[2] == 0
                            ? Encoding.ASCII.GetString(value.Slice(5, BinaryPrimitives.ReadUInt16BigEndian(value[3..])))
                            : null;
                    body = body[(4 + value.Length)..];
                }
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException) { }
            return null;
        }
    }
}
