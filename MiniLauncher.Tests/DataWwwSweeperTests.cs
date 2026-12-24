using MiniLauncher.Services;

namespace MiniLauncher.Tests;

public sealed class DataWwwSweeperTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("www").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string MakeWww()
    {
        string www = Path.Combine(_root, "data", "www");
        Directory.CreateDirectory(www);
        return www;
    }

    // Move the file aside the way the real Quarantine does, so Sweep gets a non-null destination.
    private string? Quarantine(string path)
    {
        string dest = path + ".quarantine";
        File.Move(path, dest);
        return dest;
    }

    private List<string> Sweep() =>
        DataWwwSweeper.Sweep(new[] { _root }, Quarantine, _ => { });

    [Fact]
    public void LeavesTheLegitConnCacheAlone()
    {
        string www = MakeWww();
        string conn = Path.Combine(www, "conn.data2");
        File.WriteAllText(conn, "server");
        Assert.Empty(Sweep());
        Assert.True(File.Exists(conn));
    }

    [Theory]
    [InlineData("config.data2")]
    [InlineData("config.data")]
    [InlineData("json.data2")]
    [InlineData("errorcode.data2")]
    [InlineData("errorcodetostring.data2")]
    [InlineData("threadpool.data2")]
    [InlineData("container.data2")]
    public void QuarantinesAnAutoRunLoaderOverride(string name)
    {
        string www = MakeWww();
        string file = Path.Combine(www, name);
        File.WriteAllText(file, "payload");
        var swept = Sweep();
        Assert.Single(swept);
        Assert.Equal(file, swept[0]);
        Assert.False(File.Exists(file));
    }

    [Theory]
    [InlineData("hook.dll")]
    [InlineData("payload.exe")]
    [InlineData("run.bat")]
    [InlineData("x.ps1")]
    [InlineData("mod.lua")]
    [InlineData("s.vbs")]
    public void QuarantinesProgramAndScriptFiles(string name)
    {
        string www = MakeWww();
        string file = Path.Combine(www, name);
        File.WriteAllText(file, "x");
        var swept = Sweep();
        Assert.Single(swept);
        Assert.Equal(file, swept[0]);
    }

    [Fact]
    public void FindsSuspiciousFilesInSubfolders()
    {
        string www = MakeWww();
        string sub = Path.Combine(www, "http___acchm.miniworldgame.com_4000", "67343");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "conn.data2"), "ok");           // legit, left alone
        string bad = Path.Combine(sub, "config.data2");
        File.WriteAllText(bad, "payload");                                   // override, quarantined
        var swept = Sweep();
        Assert.Single(swept);
        Assert.Equal(bad, swept[0]);
    }

    [Fact]
    public void DoesNothingWhenThereIsNoWwwCache()
    {
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        Assert.Empty(Sweep());
    }

    [Theory]
    [InlineData("config.data2", true)]
    [InlineData("conn.data2", false)]
    [InlineData("foo.data2", false)]      // unknown stem, not an auto-run loader
    [InlineData("config.txt", false)]     // loader stem but not an executed extension
    [InlineData("anything.exe", true)]
    [InlineData("readme.txt", false)]
    public void IsSuspiciousClassifies(string name, bool expected)
    {
        Assert.Equal(expected, DataWwwSweeper.IsSuspicious(Path.Combine("x", name)));
    }
}
