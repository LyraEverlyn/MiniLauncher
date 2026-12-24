using MiniLauncher.Services;

namespace MiniLauncher.Tests;

public sealed class SosSequenceTests
{
    private const int S = 0x53, O = 0x4F, A = 0x41;

    [Fact]
    public void FiresOnShiftSOS()
    {
        var seq = new SosSequence();
        var t = DateTime.UtcNow;
        Assert.False(seq.KeyDown(S, shiftDown: true, t));
        Assert.False(seq.KeyDown(O, shiftDown: true, t.AddMilliseconds(300)));
        Assert.True(seq.KeyDown(S, shiftDown: true, t.AddMilliseconds(600)));
    }

    [Fact]
    public void DoesNotFireWithoutShift()
    {
        var seq = new SosSequence();
        var t = DateTime.UtcNow;
        seq.KeyDown(S, false, t);
        seq.KeyDown(O, false, t);
        Assert.False(seq.KeyDown(S, false, t));
    }

    [Fact]
    public void ReleasingShiftMidSequenceCancels()
    {
        var seq = new SosSequence();
        var t = DateTime.UtcNow;
        seq.KeyDown(S, true, t);
        Assert.False(seq.KeyDown(O, shiftDown: false, t));      // shift let go
        Assert.False(seq.KeyDown(S, true, t));                  // only the final S so far — not a full S,O,S
    }

    [Fact]
    public void AWrongKeyBreaksTheSequence()
    {
        var seq = new SosSequence();
        var t = DateTime.UtcNow;
        seq.KeyDown(S, true, t);
        Assert.False(seq.KeyDown(A, true, t));                  // not O
        Assert.False(seq.KeyDown(S, true, t));                  // restart; only one S
    }

    [Fact]
    public void TooSlowResetsTheSequence()
    {
        var seq = new SosSequence(TimeSpan.FromSeconds(2));
        var t = DateTime.UtcNow;
        seq.KeyDown(S, true, t);
        Assert.False(seq.KeyDown(O, true, t.AddSeconds(3)));    // gap > window → O now starts nothing
        Assert.False(seq.KeyDown(S, true, t.AddSeconds(3)));
    }

    [Fact]
    public void ExtraSBeforeOStillWorks()
    {
        var seq = new SosSequence();
        var t = DateTime.UtcNow;
        seq.KeyDown(S, true, t);
        seq.KeyDown(S, true, t);                               // "S S" — still waiting for O
        seq.KeyDown(O, true, t);
        Assert.True(seq.KeyDown(S, true, t));
    }

    [Fact]
    public void FiresAgainOnASecondGesture()
    {
        var seq = new SosSequence();
        var t = DateTime.UtcNow;
        seq.KeyDown(S, true, t); seq.KeyDown(O, true, t);
        Assert.True(seq.KeyDown(S, true, t));
        seq.KeyDown(S, true, t); seq.KeyDown(O, true, t);
        Assert.True(seq.KeyDown(S, true, t));
    }
}
