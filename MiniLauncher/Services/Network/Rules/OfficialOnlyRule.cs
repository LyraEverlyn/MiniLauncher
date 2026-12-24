using System.Collections.Concurrent;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Refuses every host that is not an official game server, instead of only the known payload hosts. This
    /// catches a payload on a host nobody has listed yet. An unlisted host may be a harmless third party, so it is
    /// refused without closing the game.
    /// </summary>
    public sealed class OfficialOnlyRule : IConnectionRule
    {
        private static readonly HostFilter Official = HostFilter.OfficialOnly();

        private readonly ConcurrentDictionary<string, bool> _allowedThisSession = new(StringComparer.OrdinalIgnoreCase);

        public volatile bool Enabled;

        /// <summary>Permits one unlisted host until the launcher closes.</summary>
        public void AllowForSession(string host) => _allowedThisSession[Normalize(host)] = true;

        public Refusal? Check(ConnectionRequest request) =>
            !Enabled || Official.IsAllowed(request.Host) || _allowedThisSession.ContainsKey(Normalize(request.Host))
                ? null
                : new(RefusalKind.NotOfficial, request.Host, $"NOT OFFICIAL, REFUSED {request.Text}");

        private static string Normalize(string host) => host.Trim().TrimEnd('.').ToLowerInvariant();
    }
}
