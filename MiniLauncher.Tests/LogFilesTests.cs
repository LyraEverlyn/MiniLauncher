using MiniLauncher.Services;

namespace MiniLauncher.Tests;

public sealed class LogFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    private readonly LogFiles _files;
    public LogFilesTests() => _files = new LogFiles(_dir);
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private string[] Lines(string name) => File.ReadAllLines(Path.Combine(_dir, name));

    [Fact]
    public void EachLineGoesToTheFileOfItsKindWithItsWordsUnchanged()
    {
        LogSink log = _files.Write;
        log.Info("Game started");
        log.Network("TELEMETRY BLOCKED x");
        log.Warn("QUARANTINED y");
        log.Attack("KILL game: z");
        Assert.EndsWith(" Game started", Assert.Single(Lines("launcher.log")));
        Assert.EndsWith(" TELEMETRY BLOCKED x", Assert.Single(Lines("network.log")));
        Assert.Equal(["[WARNING] QUARANTINED y", "[ATTACK] KILL game: z"], Lines("alerts.log").Select(l => l[24..]));
        Assert.Equal([("Game started", LogKind.Protection), ("TELEMETRY BLOCKED x", LogKind.Network),
                      ("QUARANTINED y", LogKind.Warning), ("KILL game: z", LogKind.Attack)],
            _files.Read().OrderBy(e => e.Kind).Select(e => (e.Text, e.Kind)));
    }

    [Fact]
    public void ASessionIsMarkedInEveryFileButReadOnce()
    {
        _files.StartSession("1.6.2");
        Assert.All(["alerts.log", "network.log", "launcher.log"], f => Assert.EndsWith("=== MiniLauncher v1.6.2 opened ===", Assert.Single(Lines(f))));
        Assert.Equal("1.6.2", Assert.Single(_files.Read()).SessionVersion);
    }

    [Fact]
    public void AMessageWithLineBreaksStaysOneEntry()
    {
        _files.Write(LogKind.Warning, "first\r\nsecond");
        Assert.Equal("first\nsecond", Assert.Single(_files.Read()).Text);
    }

    [Fact]
    public void AFullFileMovesAsideAndItsLinesCanStillBeRead()
    {
        var small = new LogFiles(_dir, maxBytes: 100);
        for (int i = 0; i < 5; i++) small.Write(LogKind.Network, $"line {i} {new string('x', 40)}"); // two lines fill it
        Assert.Equal(2, Lines("network.old.log").Length);
        Assert.Single(Lines("network.log"));
        Assert.Equal(["line 2", "line 3", "line 4"], small.Read().Select(e => e.Text[..6]));
    }

    [Fact]
    public void ALongFileIsReadFromTheStartOfALine()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllLines(Path.Combine(_dir, "network.log"),
            Enumerable.Range(0, 20_000).Select(i => $"2026-12-25 03:00:00.000 NET host{i}"));
        var read = _files.Read();
        Assert.InRange(read.Count, 1000, 19_999);
        Assert.Equal("NET host19999", read[^1].Text);
        Assert.StartsWith("NET host", read[0].Text);
    }

    [Fact]
    public void LinesWrittenAtTheSameTimeAreAllKept()
    {
        Parallel.For(0, 200, i => _files.Write((LogKind)(i % 4), $"line {i}"));
        Assert.Equal(200, _files.Read().Count);
    }

    [Fact]
    public void TheTailMixesAllFilesInOrderOfTime()
    {
        foreach (var kind in new[] { LogKind.Network, LogKind.Attack, LogKind.Protection })
        {
            _files.Write(kind, kind.ToString());
            Thread.Sleep(5);
        }
        Assert.Equal(["Attack", "Protection"], _files.Tail(2).Select(l => l[24..]));
        Assert.Empty(new LogFiles(Path.Combine(_dir, "none")).Tail(5));
    }

    private static LogEntry Line(int second, LogKind kind, string text = "x") => new(new(2026, 12, 25, 3, 0, second), kind, text);
    private static LogEntry Opened(int second) => Line(second, LogKind.Protection, "opened") with { SessionVersion = "1.6.2" };

    [Fact]
    public void APageShowsItsOwnLinesAndTheLatestSession()
    {
        LogEntry[] all = [Opened(0), Line(1, LogKind.Network), Opened(2), Line(3, LogKind.Attack), Opened(4), Line(5, LogKind.Network)];
        Assert.Equal([all[2], all[3], all[4]], LogFilter.Page(all, LogPage.Alerts));
        Assert.Equal([all[0], all[1], all[4], all[5]], LogFilter.Page(all, LogPage.Network));
        Assert.Equal(all, LogFilter.Page(all, LogPage.All));
        Assert.Equal(0, LogFilter.LatestAlerts(all));
        Assert.Equal(1, LogFilter.LatestAlerts(all[..4]));
    }

    [Fact]
    public void OnlyNewLinesAreAddedToTheScreen()
    {
        LogEntry a = Line(1, LogKind.Network, "a"), b = Line(2, LogKind.Network, "b"), c = Line(3, LogKind.Network, "c");
        Assert.Equal([c], LogFilter.Added([a, b], [a, b, c])!);
        Assert.Equal([c], LogFilter.Added([a, b], [b, c])!); // "a" dropped off the start
        Assert.Empty(LogFilter.Added([a, b], [a, b])!);
        Assert.Equal([a], LogFilter.Added([], [a])!);
        Assert.Null(LogFilter.Added([a, c], [a, b, c])); // a line that belongs in between
        Assert.Null(LogFilter.Added([a, b], []));
    }
}
