namespace MiniLauncher.Services
{
    /// <summary>
    /// Logs the game's requests that failed: which server and page, why, after how long, and how old the login ticket
    /// was. The first of a kind is logged at once and repeats as a running count, so a burst does not flood the log.
    /// </summary>
    internal sealed class FailedRequests(LogSink log, Func<DateTimeOffset>? clock = null)
    {
        private static readonly TimeSpan Pause = TimeSpan.FromSeconds(10);
        private const int MostKinds = 300;

        private sealed class Seen { public int Count, Told; public DateTimeOffset ToldAt; public string Detail = ""; }

        private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.Now);
        private readonly Dictionary<string, Seen> _kinds = [];

        public void Add(GameRequest request, string reason, TimeSpan took)
        {
            var now = _now();
            string kind = $"{request.Name}: {reason}", line;
            lock (_kinds)
            {
                if (!_kinds.TryGetValue(kind, out var seen))
                {
                    if (_kinds.Count >= MostKinds) return;
                    _kinds[kind] = seen = new();
                }
                seen.Count++;
                seen.Detail = $"after {took.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} s{Ticket(request, now)}";
                if (seen.Told > 0 && now - seen.ToldAt < Pause) return;
                line = Line(kind, seen, now);
            }
            log.Network(line);
        }

        /// <summary>Logs the counts still held back.</summary>
        public void Flush()
        {
            string[] lines;
            lock (_kinds)
                lines = _kinds.Where(k => k.Value.Count > k.Value.Told).Select(k => Line(k.Key, k.Value, _now())).ToArray();
            foreach (string line in lines) log.Network(line);
        }

        private static string Line(string kind, Seen seen, DateTimeOffset now)
        {
            (seen.Told, seen.ToldAt) = (seen.Count, now);
            return $"REQUEST FAILED {kind}, {seen.Detail}{(seen.Count > 1 ? $", {seen.Count} times so far" : "")}";
        }

        private static string Ticket(GameRequest request, DateTimeOffset now)
        {
            if (request.TicketStamp is not { } stamp) return "";
            var away = (stamp - now).Duration();
            return $", login ticket dated {(int)away.TotalHours} h {away.Minutes} min {(stamp > now ? "from now" : "ago")}";
        }
    }
}
