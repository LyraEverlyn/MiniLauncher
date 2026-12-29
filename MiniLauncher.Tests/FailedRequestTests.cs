using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MiniLauncher.Services;

namespace MiniLauncher.Tests;

public sealed class FailedRequestTests
{
    // Encoded as the game does it (ns_http_sec.encodeS7Url), made with a separate Python copy of that function.
    private const string Hidden = "HPNfcPLwLQgGvXaUv5OivMgCLPwIc4Wly1ViaiQ7L1fAy4ViL5wBa4fAN7S6N4Vly4VlRiQqL5Yhy1Vis7Rfc4WMp4Yqy1Vly1ViLPwIc4Wly1Vis7Lwc4W_";

    [Fact]
    public void TheGamesHiddenQueryGivesTheActionAndTheTicketsDate()
    {
        var request = GameRequest.Read("shequ.miniworldgame.com", 8080,
            $"http://shequ.miniworldgame.com:8080/miniw/profile?s7={Hidden}&s7t=abcde");
        Assert.Equal("shequ.miniworldgame.com:8080/miniw/profile act=getProfile", request.Name);
        Assert.Equal(1798500000, request.TicketStamp?.ToUnixTimeSeconds());
    }

    [Theory]
    [InlineData("http://h/server/room?cmd=get_map_room_list&s2t=1798500000&auth=secret1&s2=secret2", "h:80/server/room cmd=get_map_room_list")]
    [InlineData("/miniw/x?act=<script>&token=secret1", "h:80/miniw/x")]
    [InlineData("http://h?token=secret1", "h:80/")]
    [InlineData("/x?s7=***&act=", "h:80/x")]
    public void NothingButThePageAndTheActionIsKept(string target, string name) =>
        Assert.Equal(name, GameRequest.Read("h", 80, target).Name);

    private static string? Failure(string head, byte[] body)
    {
        var watcher = new ReplyWatcher();
        foreach (byte b in Encoding.ASCII.GetBytes(head + "\r\n\r\n").Concat(body)) watcher.Add([b]);
        return watcher.Failure();
    }

    [Theory]
    [InlineData("HTTP/1.1 200 OK", "fail", "HTTP 200 \"fail\"")]
    [InlineData("HTTP/1.1 200 OK", "error:auth_fail\n", "HTTP 200 \"error:auth_fail\"")]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked", "2\r\nfa\r\n2\r\nil\r\n0\r\n\r\n", "HTTP 200 \"fail\"")]
    [InlineData("HTTP/1.1 200 OK", "{\"code\":7,\"msg\":\"token expired\",\"nick\":\"Bob\"}", "HTTP 200 \"token expired\"")]
    [InlineData("HTTP/1.1 502 Bad Gateway", "<html>", "HTTP 502")]
    [InlineData("HTTP/1.1 200 OK", "{ret=0,nick=\"fail\"}", null)]
    [InlineData("HTTP/1.1 304 Not Modified", "", null)]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked", "zz\r\nfail", null)]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked", "FF\r\nfail", null)]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Encoding: gzip", "fail", null)]
    [InlineData("HELLO", "fail", null)]
    public void AnAnswerIsJudgedByItsStatusAndShortText(string head, string body, string? expected) =>
        Assert.Equal(expected, Failure(head, Encoding.ASCII.GetBytes(body)));

    [Fact]
    public void ACompressedAnswerIsRead()
    {
        var zipped = new MemoryStream();
        using (var gzip = new GZipStream(zipped, CompressionMode.Compress)) gzip.Write("fail"u8);
        Assert.Equal("HTTP 200 \"fail\"", Failure("HTTP/1.1 200 OK\r\nContent-Encoding: gzip", zipped.ToArray()));
    }

    [Fact]
    public void ALongAnswerIsDataAndNoAnswerIsAFailure()
    {
        Assert.Null(Failure("HTTP/1.1 200 OK", Encoding.ASCII.GetBytes("auth fail" + new string(' ', 600) + ".")));
        Assert.Null(Failure("HTTP/1.1 200 OK", new byte[100_000]));
        Assert.Equal("no answer", new ReplyWatcher().Failure());
    }

    [Fact]
    public void RepeatsAreCountedInsteadOfFloodingTheLog()
    {
        var log = new List<string>();
        var now = DateTimeOffset.FromUnixTimeSeconds(1798500000);
        var failed = new FailedRequests((_, line) => log.Add(line), () => now);
        var request = new GameRequest("h:80/p act=a", now.AddMinutes(-125));
        for (int i = 0; i < 50; i++) failed.Add(request, "HTTP 200 \"fail\"", TimeSpan.FromSeconds(0.25));
        Assert.Equal("REQUEST FAILED h:80/p act=a: HTTP 200 \"fail\", after 0.3 s, login ticket dated 2 h 5 min 0 s ago", Assert.Single(log));
        now = now.AddSeconds(11);
        failed.Add(request, "HTTP 200 \"fail\"", TimeSpan.Zero);
        Assert.EndsWith(", 51 times so far", log[1]);
        failed.Flush();
        Assert.Equal(2, log.Count);
        failed.Add(request, "HTTP 200 \"fail\"", TimeSpan.Zero);
        failed.Flush();
        Assert.EndsWith(", 52 times so far", log[2]);
    }

    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nfail", "HTTP 200 \"fail\"")]
    [InlineData("", "no answer")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 7\r\n\r\n{ret=0}", null)]
    public async Task TheProxyPassesTheAnswerOnAndLogsAFailure(string answer, string? reason)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        var serving = Task.Run(async () =>
        {
            using var c = await server.AcceptTcpClientAsync();
            Assert.NotEqual(0, await c.GetStream().ReadAsync(new byte[4096]));
            await c.GetStream().WriteAsync(Encoding.ASCII.GetBytes(answer));
        });
        var log = new List<string>();
        using (var proxy = new GameProxy(HostFilter.Default(), (_, line) => { lock (log) log.Add(line); }))
        {
            Assert.Equal(answer, await Ask(proxy.Port, port));
            await serving;
            for (int i = 0; i < 100 && reason != null && !Logged(log).Any(); i++) await Task.Delay(20);
        }
        if (reason == null) Assert.Empty(Logged(log));
        else Assert.StartsWith($"REQUEST FAILED 127.0.0.1:{port}/p act=a: {reason}, after ", Assert.Single(Logged(log)));
        Assert.DoesNotContain(log, l => l.Contains("hush"));
    }

    [Fact]
    public async Task AServerThatCannotBeReachedIsLoggedEveryTimeItMatters()
    {
        var unused = new TcpListener(IPAddress.Loopback, 0);
        unused.Start();
        int port = ((IPEndPoint)unused.LocalEndpoint).Port;
        unused.Stop();
        var log = new List<string>();
        using (var proxy = new GameProxy(HostFilter.Default(), (_, line) => { lock (log) log.Add(line); }))
        {
            await Ask(proxy.Port, port);
            await Ask(proxy.Port, port);
        }
        Assert.Contains(Logged(log), l => l.Contains("no connection") && l.EndsWith("2 times so far"));
    }

    private static string[] Logged(List<string> log)
    {
        lock (log) return log.Where(l => l.StartsWith("REQUEST FAILED")).ToArray();
    }

    private static async Task<string> Ask(int proxyPort, int port)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxyPort);
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"GET http://127.0.0.1:{port}/p?act=a&token=hush HTTP/1.1\r\nHost: x\r\n\r\n"));
        using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
        return await reader.ReadToEndAsync();
    }
}
