using System.Net;
using MiniLauncher.Services;

namespace MiniLauncher.Tests;

public sealed class IpAllowlistTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]      // loopback — the local proxy
    [InlineData("192.168.1.5", true)]    // private LAN
    [InlineData("119.29.29.98", true)]   // game's Tencent DNS resolver
    [InlineData("139.199.5.123", true)]  // observed direct game endpoint
    [InlineData("43.174.218.12", true)]  // observed direct game endpoint
    [InlineData("101.44.163.69", true)]  // observed direct game endpoint
    [InlineData("43.175.224.38", true)]  // observed login gateway
    [InlineData("190.92.213.31", true)]  // observed lobby server
    [InlineData("47.52.231.177", true)]  // observed lobby server
    [InlineData("47.252.0.102", true)]   // observed login server
    [InlineData("47.252.0.103", false)]  // its neighbour is not ours
    [InlineData("165.154.193.156", true)]  // social-lobby / openroom API reached by raw IP
    [InlineData("165.154.193.157", false)] // its neighbour is not ours
    [InlineData("47.88.17.148", true)]   // map upload server reached by raw IP
    [InlineData("47.88.17.149", false)]  // its neighbour is not ours
    [InlineData("8.8.8.8", false)]       // unrelated public IP
    [InlineData("185.199.108.133", false)] // github pages — not allowed
    public void BuildCoversOfficialAndBlocksTheRest(string ip, bool expected)
    {
        var ranges = IpAllowlist.Build(dnsServers: [], resolve: _ => []);
        Assert.Equal(expected, IpAllowlist.IsAllowed(ranges, IPAddress.Parse(ip)));
    }

    [Fact]
    public void ResolvedOfficialHostAddressIsAllowed()
    {
        var resolved = IPAddress.Parse("203.0.113.7"); // stand-in for a resolved official IP
        var ranges = IpAllowlist.Build(dnsServers: [], resolve: _ => [resolved]);
        Assert.True(IpAllowlist.IsAllowed(ranges, resolved));
        Assert.False(IpAllowlist.IsAllowed(ranges, IPAddress.Parse("203.0.113.8")));
    }

    [Fact]
    public void ConfiguredDnsServerIsAllowed()
    {
        var dns = IPAddress.Parse("9.9.9.9");
        var ranges = IpAllowlist.Build(dnsServers: [dns], resolve: _ => []);
        Assert.True(IpAllowlist.IsAllowed(ranges, dns));
    }

    [Theory]
    [InlineData("10.1.2.3", "10.0.0.0/8", true)]
    [InlineData("11.0.0.1", "10.0.0.0/8", false)]
    [InlineData("172.20.5.5", "172.16.0.0/12", true)]
    [InlineData("172.32.0.1", "172.16.0.0/12", false)]
    [InlineData("1.2.3.4", "1.2.3.4/32", true)]
    [InlineData("1.2.3.5", "1.2.3.4/32", false)]
    public void CidrContainmentMatchesPrefix(string ip, string cidr, bool expected)
    {
        var range = IpRange.ParseCidr(cidr);
        uint value = IpRange.ToUInt32(IPAddress.Parse(ip));
        bool contained = (value & range.Mask) == (range.Network & range.Mask);
        Assert.Equal(expected, contained);
    }

    [Theory]
    [InlineData("10.0.0.0/8")]
    [InlineData("172.16.0.0/12")]
    [InlineData("47.252.0.102/32")]
    [InlineData("0.0.0.0/0")]
    public void RangeTextRoundTrips(string cidr) => Assert.Equal(cidr, IpRange.ParseCidr(cidr).ToString());

    [Fact]
    public void IPv6IsNeverAllowedByThisIpv4List()
    {
        var ranges = IpAllowlist.Build(dnsServers: [], resolve: _ => []);
        Assert.False(IpAllowlist.IsAllowed(ranges, IPAddress.Parse("::1")));
    }
}

public sealed class GameFirewallLayoutTests
{
    // The sizes and offsets of the 64-bit Windows structures in fwpmtypes.h. A wrong one makes Windows refuse
    // the filters, or read the wrong field.
    [Theory]
    [InlineData("FWPM_SESSION0", 72, "kernelMode", 64)]
    [InlineData("FWPM_SUBLAYER0", 72, "weight", 64)]
    [InlineData("FWPM_FILTER_CONDITION0", 40, "value", 32)]
    [InlineData("FWPM_FILTER0", 200, "actionType", 128)]
    [InlineData("FWPM_NET_EVENT2", 120, "type", 104)]
    [InlineData("FWPM_NET_EVENT2", 120, "appIdData", 72)]
    public void StructuresMatchWindows(string name, int size, string field, int offset)
    {
        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic;
        var type = (typeof(WfpSession).GetNestedType(name, hidden) ?? typeof(GameFirewall).GetNestedType(name, hidden))!;
        Assert.Equal(size, System.Runtime.InteropServices.Marshal.SizeOf(type));
        Assert.Equal(offset, (int)System.Runtime.InteropServices.Marshal.OffsetOf(type, field));
    }
}
