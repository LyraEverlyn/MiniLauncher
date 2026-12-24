using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// When the game reaches for a blocked (payload) host, saves the recent requests it made through the proxy — the
    /// plain-HTTP request just before the blocked one often shows what delivered the payload (e.g. a friend-status /
    /// room-join fetch). Best-effort; never throws.
    /// </summary>
    public sealed class BlockedHostEvidence(LogSink log, string? folder = null)
    {
        private readonly string _folder = folder ?? AppPaths.InData("evidence");
        private DateTime _last = DateTime.MinValue;

        public void Save(string host, IReadOnlyList<string> requests)
        {
            try
            {
                // One file per burst: a single trigger often hits the same host several times in a second or two
                // (e.g. 3 GitHub attempts). The first file already holds the request history that led up to it, so
                // skip the repeats instead of writing three near-identical files.
                if ((DateTime.Now - _last).TotalSeconds < 5) return;
                _last = DateTime.Now;

                Directory.CreateDirectory(_folder);
                string file = Path.Combine(_folder, $"block_{DateTime.Now:yyyyMMdd_HHmmss_fff}.txt");
                string[] lines =
                [
                    $"Blocked-host event — the game tried to reach a blocked (payload) host: {host}",
                    "(The download was refused. The game is closed too unless 'Kill on attack' is off / rescue mode.)",
                    $"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                    "",
                    "Requests the game made through the proxy just before (oldest first; HTTPS shows host only,",
                    "plain HTTP shows the full URL with sensitive query values redacted):",
                    "",
                    .. requests,
                ];
                File.WriteAllText(file, string.Join(Environment.NewLine, lines));
                log.Warn($"Saved request evidence to {file}");
            }
            catch (Exception ex) { log.Warn($"Could not save request evidence: {ex.Message}"); }
        }
    }
}
