using System.Diagnostics;
using MiniLauncher.Services;
using Xunit.Abstractions;

namespace MiniLauncher.Tests;

/// <summary>
/// Uses copies of cmd.exe as the game, because "the game runs an attacker's command" is exactly
/// what the guard has to contain.
/// </summary>
public sealed class GameGuardTests : IDisposable
{
    private static readonly string System32 = Environment.SystemDirectory;
    private static readonly string PowerShell = Path.Combine(System32, @"WindowsPowerShell\v1.0\powershell.exe");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly ITestOutputHelper _output;
    private readonly string _dir = Directory.CreateTempSubdirectory("guard").FullName;

    public GameGuardTests(ITestOutputHelper output)
    {
        _output = output;
        CopyCmd("MiniGameApp.exe");
        CopyCmd("microminiforwebbrowser.exe");
    }

    public void Dispose()
    {
        for (int i = 0; ; i++)
        {
            try { Directory.Delete(_dir, true); return; }
            catch (Exception) when (i < 20) { Thread.Sleep(100); }
        }
    }

    private string PathOf(string name) => Path.Combine(_dir, name);
    private void CopyCmd(string name) => File.Copy(Path.Combine(System32, "cmd.exe"), PathOf(name));

    private async Task<IReadOnlyList<string>> RunGame(string command, bool strict = false)
    {
        using var guard = GameGuard.Start(PathOf("MiniGameApp.exe"), $"/d /s /c \"{command}\"", strict, (_, m) => _output.WriteLine(m));
        return await guard.Completion.WaitAsync(Timeout);
    }

    private string WriteMarker(string shell) => $"{shell} -NoProfile -Command Set-Content marker.txt x";

    [Fact]
    public async Task PayloadWorksWithoutTheGuard()
    {
        using var game = Process.Start(new ProcessStartInfo(PathOf("MiniGameApp.exe"), $"/d /s /c \"{WriteMarker(PowerShell)}\"")
        {
            WorkingDirectory = _dir,
        })!;
        await game.WaitForExitAsync().WaitAsync(Timeout);
        Assert.True(File.Exists(PathOf("marker.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GameItselfRuns(bool strict)
    {
        Assert.Empty(await RunGame("echo x> marker.txt", strict));
        Assert.True(File.Exists(PathOf("marker.txt")));
    }

    [Fact]
    public async Task PowerShellIsKilledBeforeItRunsItsCommand()
    {
        var blocked = await RunGame(WriteMarker(PowerShell));
        Assert.Equal(PowerShell, Assert.Single(blocked), ignoreCase: true);
        Assert.False(File.Exists(PathOf("marker.txt")));
    }

    [Fact]
    public async Task DetachedCmdIsKilled()
    {
        var watch = Stopwatch.StartNew();
        var blocked = await RunGame($@"start """" /b {System32}\cmd.exe /c {System32}\ping.exe -n 30 127.0.0.1");
        Assert.Contains(blocked, path => path.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task ProgramDroppedIntoTheGameFolderIsKilled()
    {
        File.Copy(Path.Combine(System32, "ping.exe"), PathOf("source.bin"));
        var blocked = await RunGame("copy source.bin evil.exe & evil.exe -n 30 127.0.0.1");
        Assert.Equal(PathOf("evil.exe"), Assert.Single(blocked), ignoreCase: true);
    }

    [Fact]
    public async Task GameHelperIsAllowedButItsForeignChildIsNot()
    {
        var blocked = await RunGame(
            $"microminiforwebbrowser.exe /d /c echo x^> helper.txt & microminiforwebbrowser.exe /d /c {WriteMarker(PowerShell)}");
        Assert.True(File.Exists(PathOf("helper.txt")));
        Assert.Equal(PowerShell, Assert.Single(blocked), ignoreCase: true);
        Assert.False(File.Exists(PathOf("marker.txt")));
    }

    [Fact]
    public async Task GameExecutablesCannotBeReplacedWhileRunning()
    {
        byte[] original = File.ReadAllBytes(PathOf("microminiforwebbrowser.exe"));
        await RunGame("echo x> microminiforwebbrowser.exe & del /f microminiforwebbrowser.exe & ren microminiforwebbrowser.exe a.exe");
        Assert.Equal(original, File.ReadAllBytes(PathOf("microminiforwebbrowser.exe")));
    }

    [Fact]
    public async Task StrictModeRefusesEveryChildProcess()
    {
        await RunGame(
            $@"microminiforwebbrowser.exe /d /c echo x^> helper.txt & {System32}\cmd.exe /d /c echo x^> marker.txt & echo x> alive.txt", strict: true);
        Assert.True(File.Exists(PathOf("alive.txt")));
        Assert.False(File.Exists(PathOf("helper.txt")));
        Assert.False(File.Exists(PathOf("marker.txt")));
    }

    // The self-test harness (tools/GuardSelfTest) runs an interpreter as the game via extraAllowed.
    [Fact]
    public async Task ExtraAllowedExecutableRunsAsTheGameAndItsChildIsBlocked()
    {
        string host = Path.Combine(System32, "cmd.exe");
        using var guard = GameGuard.Start(host,
            $"/d /s /c \"{PowerShell} -NoProfile -Command Set-Content marker.txt x\"",
            false, (_, m) => _output.WriteLine(m), extraAllowed: new[] { host });
        var blocked = await guard.Completion.WaitAsync(Timeout);
        Assert.Equal(PowerShell, Assert.Single(blocked), ignoreCase: true);
    }

    [Fact]
    public async Task KillSwitchForceClosesTheWholeGameOnAForeignProcess()
    {
        var watch = Stopwatch.StartNew();
        // The game would otherwise keep pinging for 30s; the kill switch must end it when it spawns PowerShell.
        using var guard = GameGuard.Start(PathOf("MiniGameApp.exe"),
            $@"/d /s /c ""{PowerShell} -NoProfile -Command exit & {System32}\ping.exe -n 30 127.0.0.1""",
            strict: false, (_, m) => _output.WriteLine(m), killOnForeign: true);
        var blocked = await guard.Completion.WaitAsync(Timeout);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "game was not force-closed promptly");
        Assert.NotNull(guard.KillReason);
        Assert.Contains("powershell", guard.KillReason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task KillAllCanBeTriggeredExternally()
    {
        // The game stays alive with a cmd-internal loop (no child process), so nothing trips the foreign-kill
        // first and the external KillAll reason is the one that sticks.
        using var guard = GameGuard.Start(PathOf("MiniGameApp.exe"),
            "/d /c \"for /l %i in (0,0,1) do @rem\"", strict: false, (_, m) => _output.WriteLine(m), killOnForeign: true);
        await Task.Delay(500);
        Assert.Null(guard.KillReason);
        guard.KillAll("network host test.evil.com");
        await guard.Completion.WaitAsync(Timeout);
        Assert.Equal("network host test.evil.com", guard.KillReason);
    }

    [Fact]
    public async Task DisposingTheGuardClosesTheGame()
    {
        // An endless loop rather than /k, which exits at once when there is no console input, as on CI.
        using var guard = GameGuard.Start(PathOf("MiniGameApp.exe"), "/d /c \"for /l %i in (0,0,1) do @rem\"", false, (_, m) => _output.WriteLine(m));
        await Task.Delay(500);
        Process game = Assert.Single(Process.GetProcessesByName("MiniGameApp"), p => p.MainModule?.FileName == PathOf("MiniGameApp.exe"));
        guard.Dispose();
        await game.WaitForExitAsync().WaitAsync(Timeout);
    }

    /// <summary>
    /// Not an assertion: the default mode reacts after creation, so this records how often a command
    /// that needs only a few milliseconds still finishes.
    /// </summary>
    [Fact]
    public async Task MeasureHowOftenAnInstantCommandBeatsTheDefaultMode()
    {
        const int runs = 30;
        int finished = 0;
        for (int i = 0; i < runs; i++)
        {
            await RunGame($@"{System32}\cmd.exe /d /c echo x^> race{i}.txt");
            if (File.Exists(PathOf($"race{i}.txt"))) finished++;
        }
        _output.WriteLine($"RACE: {finished} of {runs} instant commands finished before being killed");
    }
}
