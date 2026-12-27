using System.Collections.Immutable;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Decides whether the game may connect to a host. Two modes:
    /// <list type="bullet">
    /// <item>Denylist (default): allow everything except known code- and paste-hosting sites. This is where
    /// the observed RCE payload is fetched from (a GitHub gist), and the game never needs them, so blocking
    /// them stops the second-stage download without breaking the game.</item>
    /// <item>Allowlist (strict): allow only the official Mini World servers and block everything else. Stronger,
    /// but it needs the full list of domains the game legitimately uses, so it is opt-in.</item>
    /// </list>
    /// A rule matches a host when the host equals it or ends with "." + rule, so "gist.githubusercontent.com"
    /// is covered by the rule "githubusercontent.com".
    /// </summary>
    public sealed class HostFilter
    {
        // Code, paste and generic file-drop hosts an attacker uses to serve a payload. The game uses none of them.
        public static readonly ImmutableArray<string> DefaultBlockedHosts =
        [
            "githubusercontent.com", "github.com", "github.io", "githubassets.com",
            "gitlab.com", "gitlab.io", "bitbucket.org", "bitbucket.io",
            "pastebin.com", "paste.ee", "hastebin.com", "hasteb.in", "ghostbin.com", "ghostbin.co",
            "rentry.co", "rentry.org", "termbin.com", "ix.io", "0x0.st", "dpaste.com", "dpaste.org",
            "controlc.com", "paste.mozilla.org", "privatebin.net", "pasted.co", "justpaste.it",
            "gitea.com", "codeberg.org", "sourcehut.org", "sr.ht", "glot.io", "repl.it", "replit.com",
            "cdn.discordapp.com", "media.discordapp.net", "discord.com",
            "transfer.sh", "anonfiles.com", "pixeldrain.com", "file.io", "gofile.io", "catbox.moe",
            "litterbox.catbox.moe", "tmpfiles.org", "oshi.at", "temp.sh", "filebin.net",
            "ngrok.io", "ngrok-free.app", "ngrok.app", "trycloudflare.com", "serveo.net", "localhost.run",
            "raw.githack.com", "rawcdn.githack.com", "jsdelivr.net", "statically.io", "gitcdn.link",
            // Exfiltration and command-and-control channels an attacker reaches after code runs.
            "api.telegram.org", "telegram.org", "webhook.site", "requestbin.com", "pipedream.net",
            "beeceptor.com", "interactsh.com", "oast.fun", "oast.online", "oast.pro", "burpcollaborator.net",
            "discordapp.com", "discord.gg", "canary.discord.com", "ptb.discord.com",
            // MoonExec cheat-injector payload host: injectdll.exe fetches its DLL from moon.freesrv.com
            // (/api/v1/payload). The game never uses it. NOTE: this only covers traffic that goes through the
            // game proxy — the injector is usually a SEPARATE process, so this is defence-in-depth, not a full
            // block; a machine-wide block (hosts file / firewall) would be needed to stop the injector itself.
            "freesrv.com",
        ];

        // The official Mini World domains read from the decompiled game scripts. Not exhaustive: some roots
        // (g_http_root, the gate and WebSocket endpoints) are handed to the game by its C++ core at runtime,
        // so this seeds a strict allowlist but is not guaranteed complete on its own.
        public static readonly ImmutableArray<string> OfficialHosts =
        [
            "mini1.cn", "miniworldgame.com", "miniworldplus.com",
            "miniaixue.com", "miniworldbox.com", "mini.me",
        ];

        // The only non-Mini World host the game's scripts call for a player feature (chat translation). Listed as
        // the exact API host: other googleapis.com names (storage, for one) serve files anybody can upload.
        public static readonly ImmutableArray<string> OfficialThirdPartyHosts = ["translation.googleapis.com"];

        // Servers the game is handed as a bare address instead of a name. Single addresses only, because the
        // neighbouring ones can be rented by anyone. A new one is refused and logged as "NOT OFFICIAL"; add it
        // here once it is confirmed.
        public static readonly ImmutableArray<string> OfficialAddresses =
        [
            "165.154.193.156", // social lobby and room list
            "47.88.17.148",    // map upload, listed under upload_org_url in the publisher's version.lua
        ];

        /// <summary>Allow only the game's own servers, refuse every other host.</summary>
        public static HostFilter OfficialOnly() =>
            new([.. OfficialHosts, .. OfficialThirdPartyHosts, .. OfficialAddresses], allowlist: true);

        // The game's own telemetry / device-info reporting endpoints. logpost2.miniworldgame.com carries
        // device_id, ip address, country, game_session_id and a click history (seen in a captured POST). These
        // are SUBDOMAINS of an official host, so the normal allow/deny rules let them through (strict mode allows
        // all of miniworldgame.com); IsTelemetry is checked separately so they can be blocked in any mode. The
        // game keeps working without them (telemetry is fire-and-forget), but if it ever misbehaves the launcher
        // has an off switch. Third-party analytics are included; the list is conservative — more reporting hosts
        // can be added after reading them off guard.log on the device.
        public static readonly ImmutableArray<string> TelemetryHosts =
        [
            "logpost.miniworldgame.com", "logpost2.miniworldgame.com",
            "google-analytics.com", "analytics.google.com", "app-measurement.com",
        ];

        /// <summary>
        /// True for a device-info / telemetry reporting host the game does not need. Matches the known report
        /// hosts and any <c>logpost*.miniworldgame.com</c> sibling.
        /// </summary>
        public static bool IsTelemetry(string host)
        {
            host = host.Trim().ToLowerInvariant().TrimEnd('.');
            if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
            foreach (string t in TelemetryHosts)
                if (host == t || host.EndsWith("." + t)) return true;
            // logpost, logpost2, logpost3, … under the official domain.
            int firstDot = host.IndexOf('.');
            if (firstDot > 0 && host[(firstDot + 1)..] == "miniworldgame.com"
                && host[..firstDot].StartsWith("logpost", StringComparison.Ordinal))
                return true;
            return false;
        }

        private readonly ImmutableHashSet<string> _hosts;
        private readonly bool _allowlist;

        public HostFilter(IEnumerable<string> hosts, bool allowlist)
        {
            _hosts = hosts.Select(h => h.Trim().ToLowerInvariant().TrimEnd('.'))
                          .Where(h => h.Length > 0)
                          .ToImmutableHashSet();
            _allowlist = allowlist;
        }

        /// <summary>The default: block the known payload-hosting sites, allow the rest.</summary>
        public static HostFilter Default() => new(DefaultBlockedHosts, allowlist: false);

        public bool IsAllowed(string host)
        {
            host = host.Trim().ToLowerInvariant().TrimEnd('.');
            // A bracketed IPv6 literal or an IP never matches a domain rule; strip the brackets so an IPv6
            // literal compares cleanly.
            if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
            bool listed = Matches(host);
            // Allowlist: allowed only if listed. Denylist: allowed unless listed.
            return _allowlist ? listed : !listed;
        }

        private bool Matches(string host)
        {
            if (_hosts.Contains(host)) return true;
            int dot = host.IndexOf('.');
            while (dot >= 0)
            {
                if (_hosts.Contains(host[(dot + 1)..])) return true;
                dot = host.IndexOf('.', dot + 1);
            }
            return false;
        }
    }
}
