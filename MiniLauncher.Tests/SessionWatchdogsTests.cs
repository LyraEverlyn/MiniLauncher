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
            var response = SessionWatchdogs.Response(killSwitch, r => closed.TrySetResult(r), r => warned.TrySetResult(r), _ => { });
            using var watchdogs = new SessionWatchdogs([dir], response, _ => { });

            string dropped = Path.Combine(dir, "payload.exe");
            await File.WriteAllTextAsync(dropped, "x");

            var expected = killSwitch ? closed : warned;
            Assert.Contains("payload.exe", await expected.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(File.Exists(dropped));
            Assert.False((killSwitch ? warned : closed).Task.IsCompleted);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
