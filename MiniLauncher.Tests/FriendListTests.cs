using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using MiniLauncher.Services;

namespace MiniLauncher.Tests;

public sealed class FriendListTests
{
    private static readonly byte[] Key = [0x11, 0xA2, 0x33, 0xC4]; // made up; the real one is never needed

    // The game's own cipher (container.lua) and URL form of base64 (http.lua).
    private static byte[] Cipher(string text) =>
        Encoding.UTF8.GetBytes(text).Select((b, i) => (byte)(((b << 3) | (b >> 5)) ^ Key[i % 4])).ToArray();
    private static string Decipher(string base64) => Encoding.UTF8.GetString(
        Convert.FromBase64String(base64).Select((b, i) => (byte)(b ^ Key[i % 4]))
               .Select(b => (byte)((b << 5) | (b >> 3))).ToArray());
    private static string Url(string json, string host = "127.0.0.1:19601", string path = "/minilb/rpc/") =>
        $"http://{host}{path}?uid=1&time=2&auth=x&extend_data=" + Uri.EscapeDataString(
            Convert.ToBase64String(Cipher(json)).Replace('+', '-').Replace('/', ';').Replace('=', '_')) + "&uin=1&ver=1.7.15";

    private const string ListCall = """["buddysvr","friend_list",[false,{"country":"VN","apiid":410}]]""";

    [Theory]
    [InlineData(ListCall)]
    [InlineData("""[ "buddysvr", "friend_list", [ false ] ]""")]
    [InlineData("[\n\t\"buddysvr\",\n\t\"friend_list\"\n]")]
    public void TheFriendListCallIsRecognised(string json) =>
        Assert.True(ChatpushRpc.Read(new Uri(Url(json)))?.IsFriendList);

    [Fact]
    public void OtherCallsAreNotTheFriendList()
    {
        Assert.False(ChatpushRpc.Read(new Uri(Url("""["buddysvr","chat_query",[5]]""")))!.IsFriendList);
        Assert.False(ChatpushRpc.Read(new Uri(Url("""["buddysvr","friend_list2",[]]""")))!.IsFriendList);
        Assert.Null(ChatpushRpc.Read(new Uri(Url("""["teamsvr","friend_list",[]]"""))));
        Assert.Null(ChatpushRpc.Read(new Uri(Url("not json at all"))));
        Assert.Null(ChatpushRpc.Read(new Uri(Url(ListCall, path: "/minilb/alloc/"))));
        Assert.Null(ChatpushRpc.Read(new Uri(Url(ListCall) + "&extend_data=AAAA")));
        Assert.Null(ChatpushRpc.Read(new Uri("http://127.0.0.1/minilb/rpc/")));
    }

    [Fact]
    public void TheAnswerKeepsPlainValuesAndDropsAnythingThatCouldRunAsCode()
    {
        var call = ChatpushRpc.Read(new Uri(Url(ListCall)))!;
        string answer = Convert.ToBase64String(Cipher(
            """[0,[{"uin":1013011401,"relation":3,"online":true,"mark":"Bạn A\"]]..os.execute('x')","statusinfo":["ingame","1","os.execute()"]},{"uin":2}]]"""));
        Assert.Equal("""[0,[{"uin":1013011401,"relation":3,"online":true,"mark":"Bạn A..os.execute(x)"},{"uin":2}]]""",
            Decipher(call.CleanFriendList(answer)!));
        Assert.Equal("[0,[]]", Decipher(call.CleanFriendList(Convert.ToBase64String(Cipher("[0,{}]")))!));
        Assert.Equal("[-1]", Decipher(call.FailureAnswer()));
    }

    [Theory]
    [InlineData("""{"a":1}""")]
    [InlineData("""[0,"os.execute()"]""")]
    [InlineData("""[0,["text"]]""")]
    [InlineData("""["0"]""")]
    [InlineData("""[0,[{"uin":1,"uin":2}]]""")]
    [InlineData("garbage")]
    public void AnAnswerThatIsNotAFriendListIsRefused(string json) =>
        Assert.Null(ChatpushRpc.Read(new Uri(Url(ListCall)))!.CleanFriendList(Convert.ToBase64String(Cipher(json))));

    [Fact]
    public async Task OnlyTheFriendListReachesTheServerWhileInvitesAreRefused()
    {
        var requests = new List<string>();
        using var server = StartServer(requests, Convert.ToBase64String(Cipher("""[0,[{"uin":7}]]""")), out int port);
        string host = $"127.0.0.1:{port}";
        using var proxy = new GameProxy(HostFilter.Default(), (_, _) => { })
        { BlockInviteChannel = true, AllowFriendList = true, OfficialOnly = true };
        proxy.AllowForSession("127.0.0.1");
        using var http = new HttpClient(new HttpClientHandler { Proxy = new AlwaysProxy(proxy.Port) })
        { Timeout = TimeSpan.FromSeconds(10) };

        Assert.Equal("""[0,[{"uin":7}]]""", Decipher(await http.GetStringAsync(Url(ListCall, host))));
        Assert.Single(requests);
        Assert.Contains("extend_data=", requests[0]);

        Assert.Equal("[-1]", Decipher(await http.GetStringAsync(Url("""["buddysvr","chat_query",[7]]""", host))));
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(Url(ListCall, host, "/minilb/alloc/"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(Url("junk", host))).StatusCode);
        proxy.AllowFriendList = false;
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(Url(ListCall, host))).StatusCode);
        Assert.Single(requests);
    }

    [Fact]
    public async Task TheFriendListIsNotFetchedFromAnUnofficialServer()
    {
        var requests = new List<string>();
        using var server = StartServer(requests, "", out int port);
        using var proxy = new GameProxy(HostFilter.Default(), (_, _) => { })
        { BlockInviteChannel = true, AllowFriendList = true, OfficialOnly = true };
        using var http = new HttpClient(new HttpClientHandler { Proxy = new AlwaysProxy(proxy.Port) });
        Assert.Equal("[-1]", Decipher(await http.GetStringAsync(Url(ListCall, $"127.0.0.1:{port}"))));
        Assert.Empty(requests);
    }

    private sealed class AlwaysProxy(int port) : IWebProxy // WebProxy skips loopback targets
    {
        public ICredentials? Credentials { get; set; }
        public Uri GetProxy(Uri destination) => new($"http://127.0.0.1:{port}");
        public bool IsBypassed(Uri host) => false;
    }

    private static TcpListener StartServer(List<string> requests, string body, out int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    using var reader = new StreamReader(client.GetStream());
                    requests.Add(await reader.ReadLineAsync() ?? "");
                    while (await reader.ReadLineAsync() is { Length: > 0 }) { }
                    await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n\r\n{body}"));
                }
            }
            catch { }
        });
        return listener;
    }
}
