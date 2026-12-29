using System.Net;
using System.Net.Sockets;
using System.Text;
using MiniLauncher.Services;

namespace MiniLauncher.Tests;

/// <summary>
/// Pins which rule wins when several refuse the same request, because the rule decides whether the game is
/// closed, and the exact log lines, because the log is what an incident is read from.
/// </summary>
public sealed class ProxyRuleOrderTests
{
    private readonly List<string> _log = [];
    private readonly List<LogKind> _kinds = [];
    private readonly List<string> _attacks = [];
    private readonly List<string> _unlisted = [];

    private GameProxy NewProxy(HostFilter? filter = null) =>
        new(filter ?? HostFilter.Default(), (kind, m) => { lock (_log) { _log.Add(m); _kinds.Add(kind); } }, _attacks.Add)
        {
            OfficialOnly = true,
            BlockInviteChannel = true,
            OnUnlisted = _unlisted.Add,
        };

    private static async Task<string> Send(GameProxy proxy, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(request + "\r\n\r\n"));
        using var reader = new StreamReader(client.GetStream());
        return await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private const string Refusal = "HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n";

    [Theory]
    [InlineData("CONNECT logpost2.miniworldgame.com:443 HTTP/1.1")]
    [InlineData("GET http://logpost2.miniworldgame.com/minilb/alloc HTTP/1.1")] // telemetry before invites
    [InlineData("CONNECT logpost2.miniworldgame.com:19601 HTTP/1.1")]
    public async Task TelemetryIsJudgedFirstAndIsNotAnAttack(string request)
    {
        using var proxy = NewProxy(new HostFilter(["logpost2.miniworldgame.com"], allowlist: false));
        Assert.Equal(Refusal, await Send(proxy, request));
        Assert.Equal(["TELEMETRY BLOCKED logpost2.miniworldgame.com (device-info report; game not closed)"], _log);
        Assert.Equal(["logpost2.miniworldgame.com"], proxy.BlockedHosts);
        Assert.Empty(proxy.UnexpectedHosts);
        Assert.Equal([LogKind.Network], _kinds);
        Assert.Empty(_attacks);
        Assert.Empty(_unlisted);
    }

    [Theory]
    [InlineData("GET http://github.com:8088/minilb/alloc HTTP/1.1", "github.com:8088/minilb/alloc")]
    [InlineData("GET http://github.com:19601/other HTTP/1.1", "github.com:19601")]
    [InlineData("CONNECT github.com:19601 HTTP/1.1", "github.com:19601")]
    [InlineData("CONNECT github.com:19701 HTTP/1.1", "github.com:19701")]
    [InlineData("CONNECT github.com:19702 HTTP/1.1", "github.com:19702")]
    public async Task InvitesAreJudgedBeforeTheHostAndAreNotAnAttack(string request, string where)
    {
        using var proxy = NewProxy();
        Assert.Equal(Refusal, await Send(proxy, request));
        Assert.Equal([$"INVITE CHANNEL BLOCKED {where} (team-invite/friend push; game not closed)"], _log);
        Assert.Equal([where], proxy.BlockedHosts);
        Assert.Empty(proxy.UnexpectedHosts);
        Assert.Equal([LogKind.Network], _kinds);
        Assert.Empty(_attacks);
    }

    [Fact]
    public async Task ARawGatewayPortOverPlainHttpIsLeftToTheHostRules()
    {
        using var proxy = NewProxy();
        await Send(proxy, "GET http://payload.example:19701/x HTTP/1.1");
        Assert.Equal(["NOT OFFICIAL, REFUSED http://payload.example:19701/x"], _log);
    }

    [Fact]
    public async Task APayloadHostIsAnAttackEveryTimeButLoggedOnce()
    {
        using var proxy = NewProxy();
        Assert.Equal(Refusal, await Send(proxy, "CONNECT raw.githubusercontent.com:443 HTTP/1.1"));
        Assert.Equal(Refusal, await Send(proxy, "GET http://raw.githubusercontent.com/a?b=1 HTTP/1.1"));
        Assert.Equal(["raw.githubusercontent.com", "raw.githubusercontent.com"], _attacks);
        Assert.Equal(["NET BLOCKED CONNECT raw.githubusercontent.com:443"], _log);
        Assert.Equal(["raw.githubusercontent.com"], proxy.UnexpectedHosts);
        Assert.Equal([LogKind.Attack], _kinds);
        Assert.Empty(_unlisted);
    }

    [Fact]
    public async Task AnUnlistedHostIsLoggedAndReportedOnce()
    {
        using var proxy = NewProxy();
        await Send(proxy, "GET http://payload.example/a?b=1 HTTP/1.1");
        await Send(proxy, "CONNECT payload.example:443 HTTP/1.1");
        Assert.Equal(["NOT OFFICIAL, REFUSED http://payload.example:80/a"], _log);
        Assert.Equal(["payload.example"], _unlisted);
        Assert.Equal(["payload.example"], proxy.UnexpectedHosts);
        Assert.Equal([LogKind.Warning], _kinds);
        Assert.Empty(_attacks);
    }

    [Fact]
    public async Task SwitchesTurnTheirOwnRuleOff()
    {
        using var proxy = NewProxy();
        proxy.BlockTelemetry = false;
        proxy.BlockInviteChannel = false;
        await Send(proxy, "GET http://github.com:19601/minilb/alloc HTTP/1.1");
        Assert.Equal(["github.com"], _attacks); // with invites allowed, the host rule still refuses it
        Assert.Equal(["NET BLOCKED http://github.com:19601/minilb/alloc"], _log);
    }

    [Fact]
    public async Task TheRequestHistoryRedactsSecretsAndLeavesTelemetryOut()
    {
        using var proxy = NewProxy();
        await Send(proxy, "CONNECT logpost2.miniworldgame.com:443 HTTP/1.1");
        await Send(proxy, "GET http://payload.example/a?token=abc&id=7 HTTP/1.1");
        await Send(proxy, "CONNECT payload.example:443 HTTP/1.1");
        Assert.Equal(["GET http://payload.example/a?token=***&id=7", "CONNECT payload.example:443"],
            proxy.RecentRequests().Select(r => r[14..])); // after "HH:mm:ss.fff  "
    }

    [Fact]
    public async Task ForwardedRequestsAreRewrittenSoTheConnectionCannotBeReused()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var proxy = NewProxy();
        proxy.OfficialOnly = false;
        var send = Send(proxy, $"GET http://127.0.0.1:{port}/x HTTP/1.1\r\nHost: a\r\nProxy-Connection: keep-alive\r\nConnection: keep-alive\r\nX: 1");
        using (var server = await listener.AcceptTcpClientAsync())
        {
            byte[] buffer = new byte[1024];
            int n = await server.GetStream().ReadAsync(buffer);
            Assert.Equal($"GET http://127.0.0.1:{port}/x HTTP/1.1\r\nHost: a\r\nX: 1\r\nConnection: close\r\n\r\n",
                Encoding.ASCII.GetString(buffer, 0, n));
        }
        await send;
        Assert.Equal([$"NET 127.0.0.1:{port} -> 127.0.0.1"], _log.Where(l => l.StartsWith("NET ")));
    }
}
