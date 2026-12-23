using MiniLauncher.Services;

namespace MiniLauncher.Tests;

public sealed class FileDropWatchdogTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("drop").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private async Task<string?> WaitForDrop(Action create)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watchdog = new FileDropWatchdog(_dir, (path, reason) => tcs.TrySetResult(reason));
        await Task.Delay(200); // let the watcher arm
        create();
        var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        return done == tcs.Task ? tcs.Task.Result : null;
    }

    [Fact]
    public async Task FiresWhenAnExecutableIsDropped()
    {
        string reason = await WaitForDrop(() => File.WriteAllText(Path.Combine(_dir, "evil.exe"), "x"))
                        ?? throw new Exception("watchdog did not fire");
        Assert.Contains("evil.exe", reason);
    }

    [Fact]
    public async Task FiresForADroppedDllInASubfolder()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "plugins"));
        string reason = await WaitForDrop(() => File.WriteAllText(Path.Combine(_dir, "plugins", "hook.dll"), "x"))
                        ?? throw new Exception("watchdog did not fire");
        Assert.Contains("hook.dll", reason);
    }

    [Fact]
    public async Task IgnoresOrdinaryGameFiles()
    {
        var result = await WaitForDrop(() =>
        {
            File.WriteAllText(Path.Combine(_dir, "screenshot.png"), "x");
            File.WriteAllText(Path.Combine(_dir, "cache.dat"), "x");
            File.WriteAllText(Path.Combine(_dir, "config.ini"), "x");
        });
        Assert.Null(result); // none of these are executables
    }

    [Theory]
    [InlineData("ai_hotfix.lua")]
    [InlineData("Block_Cfg.lua")]
    [InlineData("debug.test")]
    [InlineData("debug.cmd")]
    public async Task FiresWhenACodeInjectionFileAppears(string name)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "data", "http", "ma"));
        string reason = await WaitForDrop(() =>
            File.WriteAllText(Path.Combine(_dir, "data", "http", "ma", name), "payload"))
            ?? throw new Exception("watchdog did not fire");
        Assert.Contains(name, reason);
    }

    [Fact]
    public async Task FiresWhenTheHotfixFileIsGivenContent()
    {
        string reason = await WaitForDrop(() =>
            File.WriteAllText(Path.Combine(_dir, "dev_hotfix.lua"), "os.execute('calc')"))
            ?? throw new Exception("watchdog did not fire");
        Assert.Contains("dev_hotfix.lua", reason);
    }

    [Fact]
    public async Task IgnoresAnEmptyHotfixFile()
    {
        // The game writes an empty dev_hotfix.lua as part of normal operation.
        var result = await WaitForDrop(() =>
            File.WriteAllText(Path.Combine(_dir, "dev_hotfix.lua"), ""));
        Assert.Null(result);
    }

    [Fact]
    public async Task FiresForEachOfSeveralDroppedFiles()
    {
        var hits = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var watchdog = new FileDropWatchdog([_dir], (path, _) => hits.Add(Path.GetFileName(path)));
        await Task.Delay(200);
        File.WriteAllText(Path.Combine(_dir, "a.exe"), "x");
        File.WriteAllText(Path.Combine(_dir, "b.dll"), "x");
        await Task.Delay(1500);
        Assert.Contains("a.exe", hits);
        Assert.Contains("b.dll", hits);
    }

    [Fact]
    public async Task FiresWhenWinHotfixTxtGetsContentButNotWhileEmpty()
    {
        var empty = await WaitForDrop(() => File.WriteAllText(Path.Combine(_dir, "win_hotfix.txt"), ""));
        Assert.Null(empty); // the game may pre-create it empty

        string reason = await WaitForDrop(() =>
            File.WriteAllText(Path.Combine(_dir, "win_hotfix.txt"), "payload"))
            ?? throw new Exception("watchdog did not fire");
        Assert.Contains("win_hotfix.txt", reason);
    }

    [Fact]
    public async Task IgnoresALegitListDataFile()
    {
        // A real .list is a pure data table — it must not trip the content scan.
        var result = await WaitForDrop(() => File.WriteAllText(Path.Combine(_dir, "remote_config_101.list"),
            "{[\"LocalRemoteConfigDataKey\"]=\"cros.0134\",[\"n\"]=\"fiio.8800\"}"));
        Assert.Null(result);
    }

    [Fact]
    public async Task FiresWhenAListFileContainsCode()
    {
        string reason = await WaitForDrop(() => File.WriteAllText(Path.Combine(_dir, "evil.list"),
            "{x=loadstring(\"os.execute('calc')\")()}"))
            ?? throw new Exception("watchdog did not fire");
        Assert.Contains("evil.list", reason);
    }

    [Fact]
    public async Task WatchesASecondFolder()
    {
        // The install folder and the per-account data folder are watched together; a drop in either fires.
        string data = Directory.CreateTempSubdirectory("data").FullName;
        try
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watchdog = new FileDropWatchdog([_dir, data], (path, reason) => tcs.TrySetResult(reason));
            await Task.Delay(200);
            File.WriteAllText(Path.Combine(data, "ai_hotfix.lua"), "payload");
            var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(done == tcs.Task, "watchdog did not fire for the second folder");
            Assert.Contains("ai_hotfix.lua", tcs.Task.Result);
        }
        finally { try { Directory.Delete(data, true); } catch { } }
    }
}
