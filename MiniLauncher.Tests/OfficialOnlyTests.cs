using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using MiniLauncher.Services;

namespace MiniLauncher.Tests;

public sealed class OfficialOnlyTests
{
    // Every named host the game reached over 63 launches on the player's PC (from guard.log).
    [Theory]
    [InlineData("mwu-api2.miniworldgame.com")]
    [InlineData("mwu-api.miniworldgame.com")]
    [InlineData("mwu-cdn2.miniworldgame.com")]
    [InlineData("shequ.miniworldgame.com")]
    [InlineData("cdn-shequ.miniworldgame.com")]
    [InlineData("cdn-mnweb.miniworldgame.com")]
    [InlineData("mnweb.miniworldgame.com")]
    [InlineData("acchm.miniworldgame.com")]
    [InlineData("acchm-sgpz.miniworldgame.com")]
    [InlineData("acchm-vnz.miniworldgame.com")]
    [InlineData("update.miniworldgame.com")]
    [InlineData("group.miniworldgame.com")]
    [InlineData("mission01.miniworldgame.com")]
    [InlineData("activities-api.miniworldgame.com")]
    [InlineData("openroom.miniworldgame.com")]
    [InlineData("openroom-sgpz.miniworldgame.com")]
    [InlineData("openroom-vnz.miniworldgame.com")]
    [InlineData("ak-hwmap1.miniworldgame.com")]
    [InlineData("ak-hwmap996.miniworldgame.com")]
    [InlineData("hwmap2.miniworldgame.com")]
    [InlineData("cs-rentser-sg.miniworldgame.com")]
    [InlineData("cs-resshop-hk.miniworldgame.com")]
    [InlineData("cs-gsmgr-hk.miniworldgame.com")]
    [InlineData("prod-env-cloud-maps-sg.miniworldgame.com")]
    [InlineData("engine.miniworldgame.com")]
    [InlineData("static.miniworldgame.com")]
    [InlineData("friend.miniworldgame.com")]
    [InlineData("hwimage-cdn.mini1.cn")]
    [InlineData("webpicture.mini1.cn")]
    [InlineData("image.mini1.cn")]
    [InlineData("hwshequ.mini1.cn")]
    [InlineData("shequ.mini1.cn")]
    [InlineData("map1.mini1.cn")]
    [InlineData("ws-mdownload.mini1.cn")]
    [InlineData("tj3.mini1.cn")]
    [InlineData("credit-api.mini1.cn")]
    [InlineData("165.154.193.156")]
    [InlineData("47.88.17.148")]
    [InlineData("translation.googleapis.com")]
    public void HostsTheGameUsesArePermitted(string host) => Assert.True(HostFilter.OfficialOnly().IsAllowed(host));

    [Theory]
    [InlineData("raw.githubusercontent.com")]
    [InlineData("example.com")]
    [InlineData("storage.googleapis.com")]
    [InlineData("miniworldgame.com.evil.com")]
    [InlineData("notminiworldgame.com")]
    [InlineData("165.154.193.157")]
    [InlineData("47.88.17.149")]
    [InlineData("203.0.113.9")]
    [InlineData("2130706433")]
    [InlineData("[::1]")]
    public void EverythingElseIsRefused(string host) => Assert.False(HostFilter.OfficialOnly().IsAllowed(host));

    [Fact]
    public async Task AnUnlistedHostIsRefusedWithoutTrippingTheKillSwitchAndTheRuleCanBeTurnedOff()
    {
        using var upstream = StartUpstream(out int port, out _);
        var unlisted = new List<string>();
        using var proxy = NewProxy(onBlocked: _ => Assert.Fail("an unlisted host is not an attack"));
        proxy.OnUnlisted = unlisted.Add;

        Assert.Contains("403", await ConnectStatus(proxy, $"127.0.0.1:{port}"));
        Assert.Contains("403", await ConnectStatus(proxy, $"127.0.0.1:{port}"));
        Assert.Equal(["127.0.0.1"], unlisted); // reported once

        proxy.OfficialOnly = false;
        Assert.Contains("200", await ConnectStatus(proxy, $"127.0.0.1:{port}"));
    }

    [Fact]
    public async Task PlainHttpToAnUnlistedHostIsRefused()
    {
        using var proxy = NewProxy();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await client.GetStream().WriteAsync("GET http://payload.example/x HTTP/1.1\r\nHost: payload.example\r\n\r\n"u8.ToArray());
        Assert.Contains("403", await ReadLine(client.GetStream()));
    }

    [Fact]
    public async Task APayloadHostStillTripsTheKillSwitchAndCannotBeAllowed()
    {
        var blocked = new List<string>();
        using var proxy = NewProxy(onBlocked: blocked.Add);
        proxy.AllowForSession("raw.githubusercontent.com");
        Assert.Contains("403", await ConnectStatus(proxy, "raw.githubusercontent.com:443"));
        Assert.Equal(["raw.githubusercontent.com"], blocked);
    }

    [Fact]
    public async Task TurningTheRuleOnClosesAnOpenUnlistedConnection()
    {
        using var upstream = StartUpstream(out int port, out _);
        using var proxy = NewProxy();
        proxy.OfficialOnly = false;
        using var client = new TcpClient();
        var stream = await OpenTunnel(proxy, client, port);

        proxy.OfficialOnly = true;
        var end = stream.ReadAsync(new byte[1]).AsTask();
        Assert.Same(end, await Task.WhenAny(end, Task.Delay(5000)));
    }

    // The tunnel is to a permitted address; only the name inside the TLS greeting differs.
    [Theory]
    [InlineData("shequ.miniworldgame.com", true, false)]
    [InlineData("payload.example", false, false)]
    [InlineData("raw.githubusercontent.com", false, true)]
    public async Task TheTlsNameInsideATunnelIsCheckedToo(string name, bool reachesServer, bool isAttack)
    {
        using var upstream = StartUpstream(out int port, out var received);
        var blocked = new List<string>();
        GameProxy? proxy = null;
        IReadOnlyList<string> evidence = [];
        proxy = NewProxy(onBlocked: h => { blocked.Add(h); evidence = proxy!.RecentRequests(); });
        using var _ = proxy;
        proxy.AllowForSession("127.0.0.1");
        using var client = new TcpClient();
        var stream = await OpenTunnel(proxy, client, port);

        using var tls = new SslStream(stream);
        // The upstream is not a TLS server, so the handshake never completes; only the greeting matters.
        var handshake = tls.AuthenticateAsClientAsync(name);
        var first = await Task.WhenAny(received, handshake, Task.Delay(5000));
        Assert.Equal(reachesServer, first == received);
        Assert.Equal(isAttack ? [name] : [], blocked);
        if (isAttack) Assert.Contains(evidence, line => line.Contains(name));
        client.Close();
        try { await handshake; } catch { }
    }

    [Fact]
    public async Task NonTlsTrafficInATunnelPassesUnchanged()
    {
        using var upstream = StartUpstream(out int port, out var received);
        using var proxy = NewProxy();
        proxy.AllowForSession("127.0.0.1");
        using var client = new TcpClient();
        var stream = await OpenTunnel(proxy, client, port);
        await stream.WriteAsync("GET /ws HTTP/1.1\r\n"u8.ToArray());
        Assert.Equal("GET /ws HTTP/1.1\r\n", Encoding.ASCII.GetString(await received.WaitAsync(TimeSpan.FromSeconds(5))));
    }

    [Fact]
    public void ServerNameIsReadFromAGreetingArrivingInPieces()
    {
        byte[] hello = Hello("Shequ.miniworldgame.com");
        for (int n = 0; n < hello.Length; n++)
            Assert.False(TlsClientHello.TryRead(hello.AsSpan(0, n), out _));
        Assert.True(TlsClientHello.TryRead(hello, out string? name));
        Assert.Equal("Shequ.miniworldgame.com", name);

        // The same greeting split over two TLS records.
        byte[] split = [0x16, 3, 1, 0, 20, .. hello[5..25], 0x16, 3, 1, 0, (byte)(hello.Length - 25), .. hello[25..]];
        Assert.True(TlsClientHello.TryRead(split, out name));
        Assert.Equal("Shequ.miniworldgame.com", name);
    }

    [Fact]
    public void DamagedOrForeignGreetingsNameNoServer()
    {
        byte[] hello = Hello("a.example");
        Assert.True(TlsClientHello.TryRead("GET / HTTP/1.1"u8, out string? name));
        Assert.Null(name);
        for (int i = 9; i < hello.Length; i++) // a wrong length anywhere must not throw
        {
            byte[] bad = [.. hello];
            bad[i] = 0xFF;
            TlsClientHello.TryRead(bad, out _);
        }
    }

    private static byte[] Hello(string host)
    {
        byte[] n = Encoding.ASCII.GetBytes(host);
        byte[] sni = [0, 0, 0, (byte)(n.Length + 5), 0, (byte)(n.Length + 3), 0, 0, (byte)n.Length, .. n];
        byte[] body = [3, 3, .. new byte[32], 0, 0, 2, 0x13, 1, 1, 0, 0, (byte)sni.Length, .. sni];
        return [0x16, 3, 1, 0, (byte)(body.Length + 4), 1, 0, 0, (byte)body.Length, .. body];
    }

    private static GameProxy NewProxy(Action<string>? onBlocked = null) =>
        new(HostFilter.Default(), (_, _) => { }, onBlocked) { OfficialOnly = true };

    // Accepts connections and reports the first bytes that arrive.
    private static TcpListener StartUpstream(out int port, out Task<byte[]> received)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var source = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        received = source.Task;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync();
                    _ = Task.Run(async () =>
                    {
                        var buffer = new byte[4096];
                        try
                        {
                            int n = await client.GetStream().ReadAsync(buffer);
                            if (n > 0) source.TrySetResult(buffer[..n]);
                        }
                        catch { }
                    });
                }
            }
            catch { }
        });
        return listener;
    }

    private static async Task<NetworkStream> OpenTunnel(GameProxy proxy, TcpClient client, int port)
    {
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{port} HTTP/1.1\r\n\r\n"));
        Assert.Contains("200", await ReadLine(stream));
        Assert.Equal("", await ReadLine(stream));
        return stream;
    }

    private static async Task<string> ConnectStatus(GameProxy proxy, string target)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {target} HTTP/1.1\r\n\r\n"));
        return await ReadLine(client.GetStream());
    }

    private static async Task<string> ReadLine(NetworkStream stream)
    {
        var line = new StringBuilder();
        var one = new byte[1];
        while (await stream.ReadAsync(one) > 0 && one[0] != '\n')
            if (one[0] != '\r') line.Append((char)one[0]);
        return line.ToString();
    }
}
