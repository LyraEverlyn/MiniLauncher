using System.Net.Sockets;
using System.Text;

namespace MiniLauncher.Services
{
    /// <summary>The little of HTTP the proxy has to read and write: the request head and simple answers.</summary>
    internal static class HttpHead
    {
        /// <summary>What a refused request is answered with.</summary>
        public const string Forbidden = "HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n";

        /// <summary>What a request is answered with when its server cannot be reached.</summary>
        public const string BadGateway = "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n";

        // Read up to the end of the HTTP header block (CRLFCRLF), returning the first line and the raw bytes.
        public static async Task<(string?, byte[])> ReadAsync(NetworkStream stream, CancellationToken token)
        {
            var buffer = new List<byte>(1024);
            var one = new byte[1];
            int matched = 0;
            while (buffer.Count < 16384)
            {
                int read = await stream.ReadAsync(one, token);
                if (read == 0) break;
                buffer.Add(one[0]);
                matched = one[0] == "\r\n\r\n"[matched] ? matched + 1 : (one[0] == '\r' ? 1 : 0);
                if (matched == 4) break;
            }
            byte[] bytes = buffer.ToArray();
            int lineEnd = Array.IndexOf(bytes, (byte)'\r');
            string? line = lineEnd > 0 ? Encoding.ASCII.GetString(bytes, 0, lineEnd) : null;
            return (line, bytes);
        }

        // Rewrite an already-read HTTP request header block so the connection is not kept alive. Only the header
        // lines are touched; any request body (which is NOT in headBytes — we stop reading at CRLFCRLF) streams
        // through the pump unchanged, so Content-Length stays correct.
        public static byte[] ForceConnectionClose(byte[] headBytes)
        {
            string text = Encoding.ASCII.GetString(headBytes);
            int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0) return headBytes; // malformed; leave untouched
            string[] lines = text[..end].Split("\r\n");
            var kept = new List<string>();
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0 && (lines[i].StartsWith("Connection:", StringComparison.OrdinalIgnoreCase) ||
                              lines[i].StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase)))
                    continue;
                kept.Add(lines[i]);
            }
            kept.Add("Connection: close");
            return Encoding.ASCII.GetBytes(string.Join("\r\n", kept) + "\r\n\r\n");
        }

        public static string? HeaderValue(byte[] headBytes, string name)
        {
            foreach (string line in Encoding.ASCII.GetString(headBytes).Split("\r\n"))
            {
                int colon = line.IndexOf(':');
                if (colon > 0 && line[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    return line[(colon + 1)..].Trim();
            }
            return null;
        }

        public static (string Host, int Port) SplitHostPort(string value, int defaultPort)
        {
            // IPv6 literal: [::1]:443
            if (value.StartsWith('['))
            {
                int close = value.IndexOf(']');
                if (close > 0)
                {
                    string h = value[..(close + 1)];
                    int p = value.Length > close + 1 && value[close + 1] == ':'
                        ? int.Parse(value[(close + 2)..]) : defaultPort;
                    return (h, p);
                }
            }
            int colon = value.LastIndexOf(':');
            if (colon > 0 && int.TryParse(value[(colon + 1)..], out int port))
                return (value[..colon], port);
            return (value, defaultPort);
        }

        public static async Task WriteAsync(NetworkStream stream, string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            await stream.WriteAsync(bytes);
        }
    }
}
