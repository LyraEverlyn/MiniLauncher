namespace MiniLauncher.Services
{
    /// <summary>The pages of the log window.</summary>
    public enum LogPage { Alerts, Network, Protection, All }

    /// <summary>Chooses which log lines the log window shows.</summary>
    public static class LogFilter
    {
        /// <summary>
        /// The lines of one page. A session with nothing on this page is left out, except the latest: its heading
        /// stays, to show that the page is empty because nothing happened.
        /// </summary>
        public static List<LogEntry> Page(IReadOnlyList<LogEntry> entries, LogPage page)
        {
            var result = new List<LogEntry>();
            foreach (var entry in entries.Where(e => e.IsSession || IsOn(e, page)))
            {
                if (entry.IsSession && result.Count > 0 && result[^1].IsSession)
                    result.RemoveAt(result.Count - 1);
                result.Add(entry);
            }
            return result;
        }

        /// <summary>How many alerts there are since the launcher was last opened.</summary>
        public static int LatestAlerts(IReadOnlyList<LogEntry> entries) =>
            entries.Reverse().TakeWhile(e => !e.IsSession).Count(e => e.IsAlert);

        /// <summary>
        /// The lines to add to what is shown to get to <paramref name="next"/>, or null when it has to be shown
        /// anew. Lines that have dropped off the start of <paramref name="next"/> may stay on screen.
        /// </summary>
        public static IReadOnlyList<LogEntry>? Added(IReadOnlyList<LogEntry> shown, IReadOnlyList<LogEntry> next)
        {
            if (shown.Count == 0) return next;
            int common = next.Count;
            while (common > 0 && next[common - 1] != shown[^1]) common--;
            if (common == 0 || common > shown.Count) return null;
            return shown.Skip(shown.Count - common).SequenceEqual(next.Take(common)) ? [.. next.Skip(common)] : null;
        }

        private static bool IsOn(LogEntry entry, LogPage page) => page switch
        {
            LogPage.Alerts => entry.IsAlert,
            LogPage.Network => entry.Kind == LogKind.Network,
            LogPage.Protection => entry.Kind == LogKind.Protection,
            _ => true,
        };
    }
}
