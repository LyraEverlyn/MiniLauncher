using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Keeps the start of a server's answer as it passes through the proxy, to tell afterwards whether the request
    /// failed. The answer itself is not changed or held up.
    /// </summary>
    internal sealed partial class ReplyWatcher
    {
        private const int Kept = 4096;
        private const int LongestError = 512; // a longer answer is data, whatever words are in it

        private readonly byte[] _start = new byte[Kept];
        private int _length;
        private long _total;

        public void Add(ReadOnlySpan<byte> bytes)
        {
            _total += bytes.Length;
            int take = Math.Min(bytes.Length, Kept - _length);
            bytes[..take].CopyTo(_start.AsSpan(_length));
            _length += take;
        }

        /// <summary>Why the request failed, or null when it did not.</summary>
        public string? Failure()
        {
            if (_total == 0) return "no answer";
            string text = Encoding.Latin1.GetString(_start, 0, _length);
            if (StatusLine().Match(text) is not { Success: true } status) return null; // not HTTP
            string code = status.Groups[1].Value;

            int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            string reason = end >= 0 && _total <= Kept && Reason(text[..end], _start.AsSpan(end + 4, _length - end - 4)) is { } said
                ? $" \"{said}\"" : "";
            return code[0] >= '4' || reason.Length > 0 ? $"HTTP {code}{reason}" : null;
        }

        // Only the words that name the error are returned: the rest of an answer can be about a player.
        private static string? Reason(string head, ReadOnlySpan<byte> body)
        {
            byte[] content = body.ToArray();
            try
            {
                if (Chunked().IsMatch(head)) content = Join(content);
                if (Gzip().IsMatch(head))
                {
                    using var unzip = new GZipStream(new MemoryStream(content), CompressionMode.Decompress);
                    var plain = new byte[LongestError + 1];
                    content = plain[..unzip.ReadAtLeast(plain, plain.Length, throwOnEndOfStream: false)];
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException or ArgumentException) { return null; }
            if (content.Length > LongestError) return null;

            string text = Encoding.Latin1.GetString(content).Trim();
            if (BareFailure().IsMatch(text)) return text;
            return LoginFailure().Match(text) is { Success: true } match ? match.Value : null;
        }

        // Puts a chunked body back together: "size in hex, line end, bytes, line end", until a size of 0.
        private static byte[] Join(byte[] body)
        {
            var joined = new MemoryStream();
            int at = 0;
            while (true)
            {
                int lineEnd = Array.IndexOf(body, (byte)'\n', at);
                if (lineEnd < 0) break;
                int size = Convert.ToInt32(Encoding.ASCII.GetString(body, at, lineEnd - at).Split(';')[0].Trim(), 16);
                if (size <= 0) break;
                joined.Write(body, lineEnd + 1, size);
                at = lineEnd + 1 + size + 2;
                if (at >= body.Length) break;
            }
            return joined.ToArray();
        }

        [GeneratedRegex(@"\AHTTP/1\.[01] ([1-5]\d\d)")]
        private static partial Regex StatusLine();

        [GeneratedRegex(@"^Transfer-Encoding:.*chunked", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
        private static partial Regex Chunked();

        [GeneratedRegex(@"^Content-Encoding:.*gzip", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
        private static partial Regex Gzip();

        // The whole answer is a word such as fail, error:auth_fail or fail:checking.
        [GeneratedRegex(@"\A(fail|error)(ed)?([:_]\w{1,40}){0,3}\z", RegexOptions.IgnoreCase)]
        private static partial Regex BareFailure();

        [GeneratedRegex(@"\b(auth|sign|token|login)[ _]?(fail(ed|ure)?|err(or)?|expired?|invalid|timeout)\b", RegexOptions.IgnoreCase)]
        private static partial Regex LoginFailure();
    }
}
