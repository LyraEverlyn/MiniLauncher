using MiniLauncher.Services;

namespace MiniLauncher.Tests;

public sealed class HostFilterTests
{
    [Theory]
    [InlineData("gist.githubusercontent.com")]
    [InlineData("raw.githubusercontent.com")]
    [InlineData("GitHub.com")]
    [InlineData("objects.github.io")]
    [InlineData("pastebin.com")]
    [InlineData("cdn.discordapp.com")]
    [InlineData("files.ngrok-free.app")]
    [InlineData("a.b.c.githubusercontent.com")]
    [InlineData("api.telegram.org")]
    [InlineData("webhook.site")]
    [InlineData("canary.discord.com")]
    [InlineData("random.trycloudflare.com")]
    [InlineData("moon.freesrv.com")]
    [InlineData("freesrv.com")]
    public void DefaultBlocksPayloadHosts(string host) =>
        Assert.False(HostFilter.Default().IsAllowed(host));

    [Theory]
    [InlineData("mini1.cn")]
    [InlineData("www.mini1.cn")]
    [InlineData("account.mini1.cn")]
    [InlineData("example.com")]
    [InlineData("githubusercontent.com.evil.com")] // suffix trick must NOT match the rule
    [InlineData("notgithub.com")]
    [InlineData("201.20.3.4")]
    public void DefaultAllowsEverythingElse(string host) =>
        Assert.True(HostFilter.Default().IsAllowed(host));

    [Fact]
    public void AllowlistAllowsOnlyListedDomainsAndTheirSubdomains()
    {
        var filter = new HostFilter(new[] { "mini1.cn", "miniwan.com" }, allowlist: true);
        Assert.True(filter.IsAllowed("mini1.cn"));
        Assert.True(filter.IsAllowed("cdn.mini1.cn"));
        Assert.True(filter.IsAllowed("miniwan.com"));
        Assert.False(filter.IsAllowed("gist.githubusercontent.com"));
        Assert.False(filter.IsAllowed("mini1.cn.evil.com"));
        Assert.False(filter.IsAllowed("example.com"));
    }

    [Fact]
    public void OfficialHostsSeedAStrictAllowlistThatPassesTheGameAndBlocksTheRest()
    {
        var filter = new HostFilter(HostFilter.OfficialHosts, allowlist: true);
        Assert.True(filter.IsAllowed("account.mini1.cn"));
        Assert.True(filter.IsAllowed("www.miniworldgame.com"));
        Assert.False(filter.IsAllowed("gist.githubusercontent.com"));
        Assert.False(filter.IsAllowed("example.com"));
    }

    [Fact]
    public void HostComparisonIgnoresCaseTrailingDotAndBrackets()
    {
        var filter = new HostFilter(new[] { "github.com" }, allowlist: false);
        Assert.False(filter.IsAllowed("GitHub.com."));
        Assert.True(new HostFilter(new[] { "::1" }, allowlist: true).IsAllowed("[::1]"));
    }

    [Theory]
    [InlineData("logpost2.miniworldgame.com")]
    [InlineData("logpost.miniworldgame.com")]
    [InlineData("logpost3.miniworldgame.com")]
    [InlineData("LogPost2.MiniWorldGame.com")]
    [InlineData("google-analytics.com")]
    [InlineData("www.google-analytics.com")]
    [InlineData("app-measurement.com")]
    public void IsTelemetryMatchesReportingHosts(string host) =>
        Assert.True(HostFilter.IsTelemetry(host));

    [Theory]
    [InlineData("miniworldgame.com")]          // the official root the game needs
    [InlineData("friend.miniworldgame.com")]
    [InlineData("shequ.miniworldgame.com")]
    [InlineData("acchm.miniworldgame.com")]
    [InlineData("mini1.cn")]
    [InlineData("example.com")]
    public void IsTelemetryLeavesNeededHostsAlone(string host) =>
        Assert.False(HostFilter.IsTelemetry(host));
}
