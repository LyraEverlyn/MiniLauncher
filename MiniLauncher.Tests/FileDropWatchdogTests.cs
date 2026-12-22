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
        using var watchdog = new FileDropWatchdog(_dir, reason => tcs.TrySetResult(reason));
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
}
