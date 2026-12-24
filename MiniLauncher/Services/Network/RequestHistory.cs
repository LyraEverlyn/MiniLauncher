namespace MiniLauncher.Services
{
    /// <summary>
    /// A short, privacy-safe history of what the game asked for, so that when a blocked host forces a kill the
    /// requests that led up to it can be saved, to find where the payload came from.
    /// </summary>
    public sealed class RequestHistory
    {
        private const int Kept = 50;
        private readonly Queue<string> _recent = new();

        /// <summary>The last requests, oldest first.</summary>
        public IReadOnlyList<string> Entries
        {
            get { lock (_recent) return _recent.ToArray(); }
        }

        public void Add(string entry)
        {
            string line = $"{DateTime.Now:HH:mm:ss.fff}  {entry}";
            lock (_recent)
            {
                _recent.Enqueue(line);
                while (_recent.Count > Kept) _recent.Dequeue();
            }
        }

        // Keep the path, but redact the VALUE of any query parameter whose name looks like a secret (token, sign,
        // session, password, …) so the evidence file never records the game's own credentials.
        internal static string SanitizeUrl(string target)
        {
            int q = target.IndexOf('?');
            if (q < 0) return target;
            string query = target[(q + 1)..];
            var cleaned = query.Split('&').Select(pair =>
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) return pair;
                return IsSensitiveKey(pair[..eq]) ? pair[..eq] + "=***" : pair;
            });
            return target[..q] + "?" + string.Join("&", cleaned);
        }

        private static bool IsSensitiveKey(string key)
        {
            key = key.ToLowerInvariant();
            foreach (string s in new[] { "token", "auth", "sign", "secret", "passwd", "password", "pwd",
                                         "ticket", "session", "sessionid", "sig", "credential", "s7" })
                if (key.Contains(s)) return true;
            return false;
        }
    }
}
