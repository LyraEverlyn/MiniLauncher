using System.Net;

namespace MiniLauncher.Models
{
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

        /// <summary>The address as a host-order number, to compare with <see cref="Network"/>.</summary>
        internal static uint ToUInt32(IPAddress address)
        {
            byte[] bytes = address.GetAddressBytes();
            return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        }

        public static IpRange Single(IPAddress address) =>
            new(ToUInt32(address), 0xFFFFFFFF, 32);

        public static IpRange ParseCidr(string cidr)
        {
            int slash = cidr.IndexOf('/');
            if (slash < 0) throw new FormatException($"Not a CIDR range: {cidr}");
            var address = IPAddress.Parse(cidr[..slash]);
            int prefix = int.Parse(cidr[(slash + 1)..]);
            if (prefix is < 0 or > 32) throw new FormatException($"Bad prefix length: {cidr}");
            uint mask = prefix == 0 ? 0u : 0xFFFFFFFF << (32 - prefix);
            return new IpRange(ToUInt32(address) & mask, mask, prefix);
        }

        /// <summary>CIDR text that <see cref="ParseCidr"/> reads back.</summary>
        public override string ToString() =>
            $"{Network >> 24}.{(Network >> 16) & 255}.{(Network >> 8) & 255}.{Network & 255}/{PrefixLength}";
    }
}
