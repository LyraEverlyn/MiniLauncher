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
        DataWwwSweeper.Sweep(new[] { _root }, Quarantine, (_, _) => { });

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
    [InlineData("res.Developer.data2")]
    [InlineData("res.policyAgeControl.data2")]
    [InlineData("res.policyagecontrol.data")]
    [InlineData("client.data2")]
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

    [Theory]
    [InlineData("miniworddata110", "res.Developer.data2", false)]
    [InlineData("miniworddata110", "account_def.data2", false)]
    [InlineData("miniworddata110", "config.data2", true)]
    [InlineData("miniworddata410", "res.Developer.data2", true)]
    public void KeepsTheModulesTheChinaClientDownloads(string folder, string name, bool taken)
    {
        string dataDir = Path.Combine(_root, folder);
        string www = Path.Combine(dataDir, "data", "www", "server", "81152");
        Directory.CreateDirectory(www);
        string file = Path.Combine(www, name);
        File.WriteAllText(file, "module");
        var swept = DataWwwSweeper.Sweep(new[] { dataDir }, Quarantine, (_, _) => { });
        Assert.Equal(taken, swept.Contains(file));
        Assert.Equal(!taken, File.Exists(file));
    }

    [Fact]
    public void DoesNothingWhenThereIsNoWwwCache()
    {
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        Assert.Empty(Sweep());
    }

    [Theory]
    [InlineData("data/http/ma", "ai_hotfix.lua")]
    [InlineData("data/temp/block_test_cfg", "Block_Cfg.lua")]
    public void QuarantinesAPlantedLooseLoader(string rel, string name)
    {
        string dir = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, name);
        File.WriteAllText(file, "os.execute('x')");
        var swept = Sweep();
        Assert.Contains(file, swept);
    }

    [Fact]
    public void QuarantinesDebugFilesAtTheDataRoot()
    {
        string file = Path.Combine(_root, "debug.cmd");
        File.WriteAllText(file, "gm");
        Assert.Contains(file, Sweep());
    }

    [Fact]
    public void ContentScansListFilesButLeavesCleanOnesAlone()
    {
        string photo = Path.Combine(_root, "data", "http", "photo");
        Directory.CreateDirectory(photo);
        string clean = Path.Combine(photo, "ok.list");
        File.WriteAllText(clean, "{[\"LocalRemoteConfigDataKey\"]=\"abc\"}");
        string bad = Path.Combine(photo, "evil.list");
        File.WriteAllText(bad, "{x=loadstring(\"print(1)\")}");
        var swept = Sweep();
        Assert.Contains(bad, swept);
        Assert.DoesNotContain(clean, swept);
        Assert.True(File.Exists(clean));
    }

    [Fact]
    public void LeavesAnEmptyHotfixAloneButCatchesAFilledOne()
    {
        string ma = Path.Combine(_root, "data", "http", "ma");
        Directory.CreateDirectory(ma);
        string hotfix = Path.Combine(ma, "dev_hotfix.lua");
        File.WriteAllText(hotfix, "");          // game pre-creates it empty — benign
        Assert.Empty(Sweep());
        Assert.True(File.Exists(hotfix));
        File.WriteAllText(hotfix, "payload");   // given content — now suspicious
        Assert.Contains(hotfix, Sweep());
    }

    [Theory]
    [InlineData("config.data2", true)]
    [InlineData("conn.data2", false)]
    [InlineData("CONN.DATA2", false)]
    [InlineData("conn.data", true)]       // the game never writes this one, but would run it
    [InlineData("foo.data2", true)]       // the game never writes it, so it does not belong here
    [InlineData("config.txt", false)]     // loader stem but not an executed extension
    [InlineData("anything.exe", true)]
    [InlineData("readme.txt", false)]
    public void IsSuspiciousClassifies(string name, bool expected)
    {
        Assert.Equal(expected, DataWwwSweeper.IsSuspicious(Path.Combine("x", name)));
    }
}
