using MiniLauncher.Services;

namespace MiniLauncher.Tests;

public sealed class EmergencyModeTests
{
    private static EmergencyMode.Deps MakeDeps(List<string> order, bool throwOnClose = false)
    {
        return new EmergencyMode.Deps
        {
            RecentLog = () => { order.Add("log"); return ["line1", "line2"]; },
            Processes = () => { order.Add("proc"); return ["game (10)"]; },
            Connections = () => { order.Add("conn"); return ["tcp -> 1.2.3.4"]; },
            ChangedFiles = () => { order.Add("changed"); return ["a.data2"]; },
            MakeEvidenceDir = () => { order.Add("dir"); return "/tmp/ev"; },
            WriteEvidenceFile = (_, _) => { },
            CutNetwork = () => order.Add("cut"),
            CloseGame = () => { order.Add("close"); if (throwOnClose) throw new InvalidOperationException("boom"); },
            QuarantineAutoRun = () => { order.Add("quarantine"); return ["bad.data2"]; },
            Log = _ => { },
        };
    }

    [Fact]
    public void CollectsAllEvidenceBeforeCuttingOrClosing()
    {
        var order = new List<string>();
        EmergencyMode.Trigger("test", MakeDeps(order));

        int lastEvidence = new[] { order.IndexOf("log"), order.IndexOf("proc"),
                                   order.IndexOf("conn"), order.IndexOf("changed") }.Max();
        Assert.True(lastEvidence < order.IndexOf("cut"), "evidence must be gathered before the network is cut");
        Assert.True(lastEvidence < order.IndexOf("close"), "evidence must be gathered before the game is closed");
        // Quarantine (cleanup) runs after the game is closed.
        Assert.True(order.IndexOf("close") < order.IndexOf("quarantine"));
    }

    [Fact]
    public void ReportCapturesWhatWasFound()
    {
        var r = EmergencyMode.Trigger("a reason", MakeDeps([]));
        Assert.Equal("a reason", r.Reason);
        Assert.True(r.NetworkCut);
        Assert.True(r.GameClosed);
        Assert.Single(r.Quarantined);
        Assert.Single(r.ChangedFiles);
        Assert.Contains("mật khẩu", r.Summary);  // the phone/password guidance is always present
        Assert.Empty(r.Problems);
    }

    [Fact]
    public void AStepFailureIsRecordedButDoesNotStopTheRest()
    {
        var order = new List<string>();
        var r = EmergencyMode.Trigger("x", MakeDeps(order, throwOnClose: true));
        Assert.False(r.GameClosed);                 // close threw
        Assert.Contains(order, s => s == "quarantine"); // but cleanup still ran
        Assert.Contains(r.Problems, p => p.Contains("close the game"));
    }
}
