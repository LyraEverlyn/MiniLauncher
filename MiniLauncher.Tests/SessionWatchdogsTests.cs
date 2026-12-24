using MiniLauncher.Services;

namespace MiniLauncher.Tests;

public sealed class SessionWatchdogsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADroppedProgramIsQuarantinedInBothModesButOnlyKillModeClosesTheGame(bool killSwitch)
    {
        string dir = Path.Combine(Path.GetTempPath(), "mlsw_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var warned = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            IAttackResponse response = killSwitch
                ? new CloseGameResponse(r => closed.TrySetResult(r), _ => { })
                : new RescueModeResponse(r => warned.TrySetResult(r), (_, _) => { });
            using var watchdogs = new SessionWatchdogs([dir], response.OnAttackSign, (_, _) => { });

            string dropped = Path.Combine(dir, "payload.exe");
            await File.WriteAllTextAsync(dropped, "x");

            var expected = killSwitch ? closed : warned;
            Assert.Contains("payload.exe", await expected.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            await WaitUntilGone(dropped);
            Assert.False((killSwitch ? warned : closed).Task.IsCompleted);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task AProgramStillBeingWrittenIsQuarantinedOnceItIsReleased()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mlsw_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var watchdogs = new SessionWatchdogs([dir], _ => { }, (_, _) => { });
            string dropped = Path.Combine(dir, "slow.exe");
            using (var writer = new FileStream(dropped, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                writer.WriteByte(1);
                writer.Flush();
                await Task.Delay(1500); // longer than one quarantine attempt keeps retrying
            }
            await WaitUntilGone(dropped);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private static async Task WaitUntilGone(string path)
    {
        for (int i = 0; i < 100 && File.Exists(path); i++) await Task.Delay(100);
        Assert.False(File.Exists(path), "the dropped file was not quarantined");
    }
}
