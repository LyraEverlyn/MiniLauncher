using System.Text;

namespace MiniLauncher.Services
{
    /// <summary>
    /// What the log may say about one of the game's plain HTTP requests: the server, the page and the action. Everything
    /// else in the address can hold the login ticket or a player's data, and is never kept.
    /// </summary>
    /// <param name="Name">For example "shequ.miniworldgame.com:8080/miniw/profile act=getProfile".</param>
    /// <param name="TicketStamp">The time written in the login ticket (s2t) that signed the request, if there is one. The
    /// game's code does not say whether it is when the ticket was made or when it runs out.</param>
    internal sealed record GameRequest(string Name, DateTimeOffset? TicketStamp)
    {
        /// <summary>The Mini ID that asks, and the one asked about. Only for comparing and counting, never logged.</summary>
        public string? Account { get; init; }
        /// <inheritdoc cref="Account"/>
        public string? Player { get; init; }

        /// <summary>How long ago the ticket was dated, as the end of a log line; empty without a ticket.</summary>
        public string TicketAge(DateTimeOffset now)
        {
            if (TicketStamp is not { } stamp) return "";
            var away = (stamp - now).Duration();
            return $", login ticket dated {(int)away.TotalHours} h {away.Minutes} min {away.Seconds} s {(stamp > now ? "from now" : "ago")}";
        }

        // The game hides most queries behind base64 with its own alphabet (ns_http_sec in http.lua).
        private const string GameAlphabet = "Vg21WQ5KdRt0yNpcr9m4O3PoHaZvsLeCY8FjSwiTkUbuEBIJlAG7fqXM6xDnzh-;";
        private const int MaxPath = 100;

        /// <param name="target">The address as it stands in the request line, absolute or not.</param>
        public static GameRequest Read(string host, int port, string target)
        {
            int mark = target.IndexOf('?');
            string path = mark < 0 ? target : target[..mark];
            int scheme = path.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0)
            {
                int slash = path.IndexOf('/', scheme + 3);
                path = slash < 0 ? "/" : path[slash..];
            }
            if (path.Length > MaxPath) path = path[..MaxPath] + "...";

            string query = mark < 0 ? "" : target[(mark + 1)..];
            if (Value(query, "s7") is { } hidden) query = Decode(hidden);

            string name = $"{host}:{port}{path}";
            foreach (string key in new[] { "act", "cmd" })
                if (Value(query, key) is { Length: > 0 and <= 40 } action && action.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
                    name += $" {key}={action}";
            return new(name, Stamp(Value(query, "s2t"))) { Account = Value(query, "uin"), Player = Value(query, "op_uin") };
        }

        private static string? Value(string query, string key)
        {
            foreach (string pair in query.Split('&'))
                if (pair.StartsWith(key + "=", StringComparison.Ordinal)) return pair[(key.Length + 1)..];
            return null;
        }

        private static string Decode(string text)
        {
            var bytes = new List<byte>(text.Length);
            int bits = 0, count = 0;
            foreach (char c in text)
            {
                int value = GameAlphabet.IndexOf(c);
                if (value < 0) break; // the padding, or not this encoding
                bits = (bits << 6 | value) & 0xFFFFFF;
                count += 6;
                if (count < 8) continue;
                count -= 8;
                bytes.Add((byte)(bits >> count));
            }
            return Encoding.Latin1.GetString(bytes.ToArray());
        }

        // Only a plausible date counts: 2020 to 2100.
        private static DateTimeOffset? Stamp(string? text) =>
            long.TryParse(text, out long seconds) && seconds is > 1_577_836_800 and < 4_102_444_800
                ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
    }
}
