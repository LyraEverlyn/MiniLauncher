using System.Text;
using MiniLauncher.Services;

namespace MiniLauncher.Tests;

[Collection("Emergency controller")] // a session arms and disarms the shared handler
public sealed class GameSessionTests
{
    private sealed class View : ISessionView
    {
        public readonly List<string> Events;
        public SessionResult? Result;
        public bool ArmedWhileRunning;
        public View(List<string> events) => Events = events;
        public void ShowLaunchStatus(string? status) { }
        public void OnGameStarted() { Events.Add("running"); ArmedWhileRunning = EmergencyController.IsArmed; }
        public void OnGameExited(SessionResult result) { Events.Add("exited"); Result = result; }
        public void Warn(string text) => Events.Add("warn " + text);
        public void PresentEmergency(EmergencyReport report, bool manual) { }
    }

    private sealed class Layer(string name, List<string> events, bool fails = false) : ISessionLayer
    {
        public Task StartAsync(SessionContext context)
        {
            events.Add("start " + name);
            return fails ? Task.FromException(new InvalidOperationException(name)) : Task.CompletedTask;
        }
        public void Dispose() => events.Add($"stop {name}{(EmergencyController.IsArmed ? " while armed" : "")}");
    }

    private static SessionContext Context(ISessionView view, bool killSwitch = true, string exe = "/game/MiniGameApp.exe",
        string arguments = "") =>
        new(exe, arguments, new LaunchOptions(Strict: false, NetFilter: true, killSwitch, BlockTelemetry: true), view, (_, _) => { });

    [Fact]
    public async Task LayersStartInOrderAndStopInReverseWithTheEmergencyDisarmedFirst()
    {
        var events = new List<string>();
        EmergencyController.Handler = (_, _) => { };
        await new GameSession([new Layer("a", events), new Layer("b", events)]).RunAsync(Context(new View(events)));
        Assert.Equal(["start a", "start b", "running", "stop b", "stop a"], events);
        Assert.False(EmergencyController.IsArmed);
    }

    [Fact]
    public async Task WhenAProtectionFailsNothingAfterItStarts()
    {
        var events = new List<string>();
        var session = new GameSession([new Layer("a", events), new Layer("b", events, fails: true), new Layer("game", events)]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync(Context(new View(events))));
        Assert.Equal(["start a", "start b", "stop b", "stop a"], events);
    }

    [Fact]
    public void EveryProtectionThatMustPrecedeTheGameDoes()
    {
        using var tray = new Layer("tray", []);
        Assert.Equal(
        [
            typeof(EmergencyLayer), typeof(PreLaunchSweepLayer), typeof(NetworkLayer), typeof(FolderIntegrityLayer),
            typeof(ReadFenceLayer), typeof(GameLayer), typeof(LoadGuardLayer),
            typeof(SpawnWatchLayer), typeof(WatchdogsLayer), typeof(Layer),
        ], GameSession.StandardLayers(tray).Select(l => l.GetType()));
    }

    [Fact]
    public void KillOnAttackSendsAttackSignsToTheEmergencyResponse()
    {
        var fired = new List<string>();
        EmergencyController.Handler = (reason, manual) => fired.Add($"{reason} {manual}");
        try { Context(new View([])).Response.OnAttackSign("dropped"); }
        finally { EmergencyController.Handler = null; }
        Assert.Equal(["dropped False"], fired);
    }

    [Fact]
    public void RescueModeOnlyWarns()
    {
        var events = new List<string>();
        EmergencyController.Handler = (_, _) => events.Add("closed");
        try
        {
            var response = Context(new View(events), killSwitch: false).Response;
            response.OnAttackSign("dropped");
            response.OnPayloadHost("github.com");
        }
        finally { EmergencyController.Handler = null; }
        Assert.Equal(["warn Đã chặn một dấu hiệu tấn công, game vẫn mở (chế độ cứu acc): dropped"], events);
    }

    // The real guard and token, with a copy of cmd.exe as the game.
    [Fact]
    public async Task ARealGameRunsWithoutTheLaunchersRightsAndItsForeignChildEndsTheSession()
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = Directory.CreateTempSubdirectory("session").FullName;
        try
        {
            string exe = Path.Combine(dir, GameLaunch.Executable);
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), exe);
            string ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
            var log = new List<string>();
            var view = new View([]);
            var context = new SessionContext(exe, $"/d /s /c \"\"{ping}\" -n 30 127.0.0.1\"",
                new LaunchOptions(Strict: false, NetFilter: false, KillSwitch: true, BlockTelemetry: true), view,
                (_, m) => { lock (log) log.Add(m); });
            await new GameSession([new GameLayer((_, _) => { })]).RunAsync(context).WaitAsync(TimeSpan.FromSeconds(60));

            Assert.True(view.ArmedWhileRunning);
            Assert.False(EmergencyController.IsArmed);
            Assert.Contains(view.Result!.BlockedPrograms, p => p.EndsWith("ping.exe", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("foreign program", view.Result.KillReason);
            Assert.True(view.Result.HasFindings);
            Assert.Contains("Game started without admin rights (normal-user token, Low integrity)", log);
            Assert.DoesNotContain(log, l => l.Contains("could not lower"));
        }
        finally { await DeleteAsync(dir); }
    }

    private static async Task DeleteAsync(string dir)
    {
        for (int i = 0; i < 20; i++)
        {
            try { Directory.Delete(dir, true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(100); }
        }
    }

    [Fact]
    public void TheCommandLineIsTheOneTheGameExpects()
    {
        string arguments = GameLaunch.Arguments("WINaa", "bb", "410");
        Assert.StartsWith("parenthwnd=0&baseinfo=", arguments);
        Assert.EndsWith("*", arguments);
        string info = arguments["parenthwnd=0&baseinfo=".Length..^1];
        Assert.DoesNotContain("=", info);
        Assert.Equal("account=MNWPC&deviceId=WINaa&sessionId=bb&userNames=&openstring=&apiid=410",
            Encoding.UTF8.GetString(Convert.FromBase64String(info.PadRight((info.Length + 3) / 4 * 4, '='))));
        Assert.NotEqual(GameLaunch.NewArguments("410"), GameLaunch.NewArguments("410"));
    }

    [Fact]
    public void ABurstOfBlocksSavesOneEvidenceFile()
    {
        string dir = Directory.CreateTempSubdirectory("evidence").FullName;
        try
        {
            var evidence = new BlockedHostEvidence((_, _) => { }, dir);
            evidence.Save("github.com", ["12:00:00.000  GET http://a/b"]);
            evidence.Save("github.com", []);
            string text = File.ReadAllText(Assert.Single(Directory.GetFiles(dir, "block_*.txt")));
            Assert.Contains("blocked (payload) host: github.com", text);
            Assert.EndsWith("12:00:00.000  GET http://a/b", text);
        }
        finally { Directory.Delete(dir, true); }
    }

    // Reported by a player: every ordinary session ended with a box listing the telemetry and invite blocks.
    [Theory]
    [InlineData("logpost1.miniworldgame.com:443", false)]
    [InlineData("shequ.miniworldgame.com:19601", false)]
    [InlineData("payload.example:443", true)]
    [InlineData("raw.githubusercontent.com:443", true)]
    public async Task OnlyAnUnexpectedHostIsWorthAMessageAfterPlay(string target, bool message)
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = Directory.CreateTempSubdirectory("session").FullName;
        try
        {
            string exe = Path.Combine(dir, GameLaunch.Executable);
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), exe);
            using var proxy = new GameProxy(HostFilter.Default(), (_, _) => { }) { BlockInviteChannel = true, OfficialOnly = true };
            using (var client = new System.Net.Sockets.TcpClient("127.0.0.1", proxy.Port))
            {
                await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {target} HTTP/1.1\r\n\r\n"));
                await new StreamReader(client.GetStream()).ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            var view = new View([]);
            var log = new List<string>();
            var context = new SessionContext(exe, "/d /c exit",
                new LaunchOptions(Strict: false, NetFilter: true, KillSwitch: true, BlockTelemetry: true), view,
                (_, m) => { lock (log) log.Add(m); }) { Proxy = proxy };
            await new GameSession([new GameLayer((_, _) => { })]).RunAsync(context).WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(message, view.Result!.HasFindings);
            Assert.Contains(log, l => l.StartsWith("Game exited") && l.Contains("1 hosts blocked"));
        }
        finally { await DeleteAsync(dir); }
    }

    [Fact]
    public void TheSummaryListsOnlyWhatWasFound()
    {
        Assert.False(new SessionResult(null, [], [], null, []).HasFindings);
        var result = new SessionResult("x", [@"C:\a.exe", @"c:\A.exe"], ["github.com"], null, []);
        Assert.Equal("The game was force-closed because x.\n\n" +
            "Programs the game tried to start (blocked):\n  C:\\a.exe (x2)\n\n" +
            "Network hosts the game tried to reach (blocked):\n  github.com", result.Describe());
    }
}
