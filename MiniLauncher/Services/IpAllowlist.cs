using System.Net;
using System.Net.Sockets;

namespace MiniLauncher.Services
{
    /// <summary>
    /// The set of IPv4 ranges the game is allowed to reach while the strict firewall is on. Strict mode is for
    /// solo play: it permits the official Mini World / Tencent servers, the machine's DNS servers and loopback
    /// (the local filtering proxy), and blocks everything else — including the many changing IPs that peer-to-
    /// peer rooms connect to, which is exactly the friend/room attack surface.
    /// <para>
    /// The allowlist is built fresh each time strict mode is turned on: the official hostnames are resolved to
    /// their current IPs (so it tracks DNS changes) and merged with the static ranges below. It is deliberately
    /// generous on the official side and easy to extend — the launcher logs every address the firewall blocks
    /// so a legitimately-needed server can be added after a clean play session.
    /// </para>
    /// </summary>
    public static class IpAllowlist
    {
        /// <summary>CIDR ranges that are always permitted: loopback (the local proxy) and private LAN.</summary>
        private static readonly string[] AlwaysAllowed =
        [
            "127.0.0.0/8",      // loopback — the local filtering proxy
            "10.0.0.0/8",       // private LAN
            "172.16.0.0/12",    // private LAN
            "192.168.0.0/16",   // private LAN
            "169.254.0.0/16",   // link-local (but NOT 169.254.169.254 alone — see DangerousHosts)
        ];

        // Observed direct game endpoints plus the Tencent cloud blocks the official servers sit in. These are a
        // seed, not an exhaustive list; see the class summary.
        private static readonly string[] OfficialRanges =
        [
            "119.29.0.0/16",    // Tencent DNSPod (119.29.29.98 = the game's resolver)
            "139.199.0.0/16",   // Tencent Cloud (observed 139.199.5.123)
            "43.174.0.0/16",    // Tencent Cloud (observed 43.174.218.12)
            "43.175.0.0/16",    // Tencent Cloud: the login gateway moves between this and 43.174 (observed 43.175.224.38:4004)
            "101.44.0.0/16",    // observed 101.44.163.69
            "190.92.212.0/23",  // Huawei Cloud Singapore: lobby server (190.92.213.31:19702), next to update.miniworldgame.com
            "120.24.0.0/16",    // hardcoded in game scripts
            "211.159.0.0/16",
            "121.37.0.0/16",
            "124.70.0.0/16",
            // Overseas login and lobby servers (Alibaba Cloud), seen at every login. Single addresses, because
            // anyone can rent a neighbouring one.
            "47.252.0.102/32",  // port 8012
            "47.90.98.11/32",   // port 8001
            "47.52.231.177/32", // port 8001, used in turn with the one above
            // The social-lobby / openroom room-list API, reached by raw IP (no hostname) on :8080 through the
            // local proxy each time the interactive lobby opens. The game is handed this address by a gate
            // response rather than by DNS, so no OfficialHostname covers it; with strict mode on, the proxy
            // refused it and the whole social lobby (and "create room") failed to load. Scloud Singapore, the
            // same provider the game rents for its openroom servers. Kept as a single address — its neighbours
            // are rented by anyone — so if the lobby is refused again with a different 165.154.193.x address,
            // read it from the log and add that one too.
            "165.154.193.156/32",
        ];

        /// <summary>Hostnames resolved to their current IPs each time strict mode is enabled.</summary>
        public static readonly string[] OfficialHostnames =
        [
            "www.mini1.cn", "account.mini1.cn", "mini1.cn",
            "www.miniworldgame.com", "miniworldgame.com",
            "www.miniworldplus.com", "miniworldplus.com",
            // Used at login and in the lobby. acchm is the login gateway, whose address changes between sessions.
            "acchm.miniworldgame.com", "update.miniworldgame.com", "group.miniworldgame.com",
            "shequ.miniworldgame.com", "openroom-vnz.miniworldgame.com", "openroom.miniworldgame.com", "openroom-hk.miniworldgame.com",
            "mwu-api.miniworldgame.com",
            "mission01.miniworldgame.com", "activities-api.miniworldgame.com", "cdn-mnweb.miniworldgame.com",
            "logpost1.miniworldgame.com", "logpost2.miniworldgame.com", "hwimage-cdn.mini1.cn",
            "cs-rentser-hk.miniworldgame.com", "hwshequ.mini1.cn",
            // Named in the game's own logs.
            "mwu-api2.miniworldgame.com", "mwu-cdn2.miniworldgame.com", "engine.miniworldgame.com",
            "update-hot.miniworldgame.com", "ww-hwmdownload.mini1.cn", "hwmdownload.mini1.cn",
            // Social-lobby, room-assignment and map servers the game connects to directly. Resolved here so the
            // firewall holds their current IPs the moment strict mode is turned on, before the game warms up its
            // own DNS — that gap is what refused the lobby/friend server (183.87.99.86) and the lobby node
            // (190.92.213.31) in the first seconds of early strict sessions.
            "friend.miniworldgame.com",
            "cs-gsmgr-hk.miniworldgame.com", "cs-gsmgr-sg.miniworldgame.com",
            "cs-rentser-sg.miniworldgame.com", "cs-resshop-hk.miniworldgame.com",
            "openroom-sg.miniworldgame.com",
            "credit-api.mini1.cn", "map0.mini1.cn", "map1.mini1.cn", "shequ.mini1.cn", "operate.mini1.cn",
            "openroom.mini1.cn", "friend.mini1.cn", "hwopenroom.mini1.cn", "hwfriend.mini1.cn", "hwmail.mini1.cn",
        ];

        /// <summary>Builds the permitted ranges. <paramref name="resolve"/> lets tests inject resolution.</summary>
        public static IReadOnlyList<IpRange> Build(
            IEnumerable<IPAddress> dnsServers,
            Func<string, IEnumerable<IPAddress>>? resolve = null)
        {
            resolve ??= DefaultResolve;
            var ranges = new List<IpRange>();

            foreach (string cidr in AlwaysAllowed) ranges.Add(IpRange.ParseCidr(cidr));
            foreach (string cidr in OfficialRanges) ranges.Add(IpRange.ParseCidr(cidr));

            foreach (var dns in dnsServers)
                if (dns.AddressFamily == AddressFamily.InterNetwork)
                    ranges.Add(IpRange.Single(dns));

            foreach (string host in OfficialHostnames)
                foreach (var ip in resolve(host))
                    if (ip.AddressFamily == AddressFamily.InterNetwork)
                        ranges.Add(IpRange.Single(ip));

            return ranges;
        }

        private static IEnumerable<IPAddress> DefaultResolve(string host)
        {
            try { return Dns.GetHostAddresses(host); }
            catch { return []; }
        }

        /// <summary>True if any permitted range contains the address.</summary>
        public static bool IsAllowed(IReadOnlyList<IpRange> ranges, IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            uint value = ToUInt32(address);
            foreach (var range in ranges)
                if ((value & range.Mask) == (range.Network & range.Mask)) return true;
            return false;
        }

        internal static uint ToUInt32(IPAddress address)
        {
            byte[] bytes = address.GetAddressBytes();
            return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        }
    }

    /// <summary>An IPv4 range as a network address and mask, both host-order (big-endian) unsigned ints.</summary>
    public readonly struct IpRange
    {
        public uint Network { get; }
        public uint Mask { get; }
        public int PrefixLength { get; }

        private IpRange(uint network, uint mask, int prefix)
        {
            Network = network;
            Mask = mask;
            PrefixLength = prefix;
        }

        public static IpRange Single(IPAddress address) =>
            new(IpAllowlist.ToUInt32(address), 0xFFFFFFFF, 32);

        public static IpRange ParseCidr(string cidr)
        {
            int slash = cidr.IndexOf('/');
            if (slash < 0) throw new FormatException($"Not a CIDR range: {cidr}");
            var address = IPAddress.Parse(cidr[..slash]);
            int prefix = int.Parse(cidr[(slash + 1)..]);
            if (prefix is < 0 or > 32) throw new FormatException($"Bad prefix length: {cidr}");
            uint mask = prefix == 0 ? 0u : 0xFFFFFFFF << (32 - prefix);
            return new IpRange(IpAllowlist.ToUInt32(address) & mask, mask, prefix);
        }

        /// <summary>CIDR text that <see cref="ParseCidr"/> reads back.</summary>
        public override string ToString() =>
            $"{Network >> 24}.{(Network >> 16) & 255}.{(Network >> 8) & 255}.{Network & 255}/{PrefixLength}";
    }
}
