namespace MiniLauncher.Services
{
    /// <summary>
    /// Counts how often the game loads player profiles and room lists, in stretches of ten seconds, and how many of those
    /// loads failed. A failure alone does not say whether the server refuses everything, one player, or only a rush.
    /// </summary>
    internal sealed class LoadCounter(LogSink log, Func<DateTimeOffset>? clock = null)
    {
        private static readonly TimeSpan Stretch = TimeSpan.FromSeconds(10);

        private sealed class Counts
        {
            public DateTimeOffset Start;
            public GameRequest Last = null!;
            public int Total, Failed, OwnFailed;
            public readonly Dictionary<long, int> PerSecond = [];
            public readonly HashSet<string> Loaded = [], Refused = [];
        }

        private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.Now);
        private readonly Dictionary<string, Counts> _pages = [];
        private string? _account;

        private static bool IsWatched(GameRequest request) =>
            request.Name.Contains(" act=getProfile", StringComparison.Ordinal) ||
            request.Name.Contains("/server/room", StringComparison.Ordinal);

        /// <param name="failed">Whether the request failed, for any reason.</param>
        public void Add(GameRequest request, bool failed)
        {
            var now = _now();
            var lines = new List<string>();
            lock (_pages)
            {
                if (request.Account is { } account && account != _account)
                {
                    lines.Add(_account == null ? "The game is using an account" : "The game changed to another account");
                    _account = account;
                }
                foreach (var (page, old) in _pages.Where(p => now - p.Value.Start >= Stretch).ToArray())
                {
                    lines.Add(Line(page, old));
                    _pages.Remove(page);
                }
                if (IsWatched(request))
                {
                    if (!_pages.TryGetValue(request.Name, out var counts)) _pages[request.Name] = counts = new() { Start = now };
                    counts.Last = request;
                    counts.Total++;
                    long second = now.ToUnixTimeSeconds();
                    counts.PerSecond[second] = counts.PerSecond.GetValueOrDefault(second) + 1;
                    if (failed) counts.Failed++;
                    if (request.Player is { } player)
                    {
                        (failed ? counts.Refused : counts.Loaded).Add(player);
                        if (failed && player == request.Account) counts.OwnFailed++;
                    }
                }
            }
            foreach (string line in lines) log.Network(line);
        }

        /// <summary>Logs the stretches still being counted.</summary>
        public void Flush()
        {
            string[] lines;
            lock (_pages)
            {
                lines = _pages.Select(p => Line(p.Key, p.Value)).ToArray();
                _pages.Clear();
            }
            foreach (string line in lines) log.Network(line);
        }

        // Says how many players, never which.
        private static string Line(string page, Counts counts)
        {
            string line = $"LOADS from {counts.Start:HH:mm:ss} {page}: {counts.Total - counts.Failed} ok, {counts.Failed} failed, " +
                $"at most {counts.PerSecond.Values.Max()} answered in one second{counts.Last.TicketAge(counts.Start)}";
            if (counts.Refused.Count > 0)
                line += $"; failed for {counts.Refused.Count} player(s), of whom {counts.Refused.Count(counts.Loaded.Contains)} also loaded" +
                    (counts.OwnFailed > 0 ? ", own profile among them" : "");
            return line;
        }
    }
}
