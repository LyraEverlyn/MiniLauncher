using System.Net;
using System.Net.Sockets;
using System.Text;
using MiniLauncher.Services;
using Xunit.Abstractions;

namespace MiniLauncher.Tests;

public sealed class GameProxyTests
{
    private readonly ITestOutputHelper _output;
    public GameProxyTests(ITestOutputHelper output) => _output = output;

    // A tiny upstream server that, once connected, sends a line and echoes anything it receives.
    private static TcpListener StartUpstream(out int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await listener.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(async () =>
                {
                    using (c)
                    {
                        var s = c.GetStream();
                        await s.WriteAsync("HELLO\n"u8.ToArray());
                        var buf = new byte[1024];
                        int n;
                        try { while ((n = await s.ReadAsync(buf)) > 0) await s.WriteAsync(buf.AsMemory(0, n)); }
                        catch { }
                    }
                });
            }
        });
        return listener;
    }

    private static async Task<(TcpClient, NetworkStream)> ConnectTo(int proxyPort)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxyPort);
        return (client, client.GetStream());
    }

    private static async Task<string> ReadLine(NetworkStream s)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (await s.ReadAsync(one) > 0 && one[0] != (byte)'\n') { if (one[0] != (byte)'\r') sb.Append((char)one[0]); }
        return sb.ToString();
    }

    [Fact]
    public async Task ConnectToAllowedHostIsTunnelled()
    {
        using var upstream = StartUpstream(out int upstreamPort);
        // 127.0.0.1 is not on the denylist, so the default filter allows it.
        using var proxy = new GameProxy(HostFilter.Default(), (_, m) => _output.WriteLine(m));

        var (client, stream) = await ConnectTo(proxy.Port);
        using (client)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{upstreamPort} HTTP/1.1\r\n\r\n"));
            Assert.Contains("200", await ReadLine(stream)); // Connection Established
            Assert.Equal("", await ReadLine(stream));              // blank line ending the CONNECT response

            Assert.Equal("HELLO", await ReadLine(stream));   // upstream greeting flows through
            await stream.WriteAsync("ping\n"u8.ToArray());
            Assert.Equal("ping", await ReadLine(stream));     // echo flows back
        }
        Assert.Empty(proxy.BlockedHosts);
    }

    [Fact]
    public async Task ConnectToBlockedHostIsRefusedWithoutConnecting()
    {
        using var proxy = new GameProxy(HostFilter.Default(), (_, m) => _output.WriteLine(m));
        var (client, stream) = await ConnectTo(proxy.Port);
        using (client)
        {
            await stream.WriteAsync("CONNECT gist.githubusercontent.com:443 HTTP/1.1\r\n\r\n"u8.ToArray());
            Assert.Contains("403", await ReadLine(stream));
        }
        Assert.Contains("gist.githubusercontent.com", proxy.BlockedHosts);
    }

    [Fact]
    public async Task PlainHttpToBlockedHostIsRefused()
    {
        using var proxy = new GameProxy(HostFilter.Default(), (_, m) => _output.WriteLine(m));
        var (client, stream) = await ConnectTo(proxy.Port);
        using (client)
        {
            await stream.WriteAsync(
                "GET http://raw.githubusercontent.com/x/y HTTP/1.1\r\nHost: raw.githubusercontent.com\r\n\r\n"u8.ToArray());
            Assert.Contains("403", await ReadLine(stream));
        }
        Assert.Contains("raw.githubusercontent.com", proxy.BlockedHosts);
    }

    [Fact]
    public async Task PlainHttpToAllowedHostIsForwarded()
    {
        using var upstream = StartUpstream(out int upstreamPort);
        using var proxy = new GameProxy(HostFilter.Default(), (_, m) => _output.WriteLine(m));
        var (client, stream) = await ConnectTo(proxy.Port);
        using (client)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"GET http://127.0.0.1:{upstreamPort}/x HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n"));
            Assert.Equal("HELLO", await ReadLine(stream)); // reached the upstream
        }
    }

    [Fact]
    public async Task OnBlockedCallbackFiresForABlockedHost()
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proxy = new GameProxy(HostFilter.Default(), (_, m) => _output.WriteLine(m), onBlocked: h => tcs.TrySetResult(h));
        var (client, stream) = await ConnectTo(proxy.Port);
        using (client)
        {
            await stream.WriteAsync("CONNECT gist.githubusercontent.com:443 HTTP/1.1\r\n\r\n"u8.ToArray());
            await ReadLine(stream);
        }
        var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(tcs.Task, done);
        Assert.Equal("gist.githubusercontent.com", tcs.Task.Result);
    }

    [Fact]
    public async Task ProxyCountsConnections()
    {
        using var proxy = new GameProxy(HostFilter.Default(), (_, m) => _output.WriteLine(m));
        var (client, stream) = await ConnectTo(proxy.Port);
        using (client)
        {
            await stream.WriteAsync("CONNECT blocked.pastebin.com:443 HTTP/1.1\r\n\r\n"u8.ToArray());
            await ReadLine(stream);
        }
        await Task.Delay(100);
        Assert.True(proxy.ConnectionCount >= 1);
    }

    // What the game sees from an upstream on loopback: "200" when tunnelled, "502" when strict mode refuses it.
    private static async Task<string> StatusOf(GameProxy proxy, int upstreamPort)
    {
        var (client, stream) = await ConnectTo(proxy.Port);
        using (client)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{upstreamPort} HTTP/1.1\r\n\r\n"));
            return await ReadLine(stream);
        }
    }

    [Fact]
    public async Task StrictRangesLimitTheProxyAndCanBeTurnedOffAgain()
    {
        using var upstream = StartUpstream(out int port);
        using var proxy = new GameProxy(HostFilter.Default(), (_, m) => _output.WriteLine(m),
            onBlocked: _ => Assert.Fail("strict mode must not trip the kill switch"));

        proxy.StrictRanges = [IpRange.ParseCidr("203.0.113.0/24")];
        Assert.Contains("502", await StatusOf(proxy, port));
        proxy.StrictRanges = [IpRange.ParseCidr("127.0.0.0/8")];
        Assert.Contains("200", await StatusOf(proxy, port));
        proxy.StrictRanges = null;
        Assert.Contains("200", await StatusOf(proxy, port));
        Assert.Empty(proxy.BlockedHosts);
    }

    [Fact]
    public async Task TurningStrictOnClosesAnOpenConnectionThatIsNotPermitted()
    {
        using var upstream = StartUpstream(out int port);
        using var proxy = new GameProxy(HostFilter.Default(), (_, m) => _output.WriteLine(m));
        var (client, stream) = await ConnectTo(proxy.Port);
        using (client)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{port} HTTP/1.1\r\n\r\n"));
            await ReadLine(stream);
            await ReadLine(stream);
            Assert.Equal("HELLO", await ReadLine(stream));

            proxy.StrictRanges = [IpRange.ParseCidr("203.0.113.0/24")];
            var end = stream.ReadAsync(new byte[1]).AsTask();
            Assert.Same(end, await Task.WhenAny(end, Task.Delay(TimeSpan.FromSeconds(5))));
        }
    }
}
