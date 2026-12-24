using MiniLauncher.Services;

namespace MiniLauncher.Tests;

[Collection("Emergency controller")] // its handler is one shared slot
public sealed class EmergencyControllerTests : IDisposable
{
    public void Dispose() => EmergencyController.Handler = null;

    [Fact]
    public void NothingHappensOutsideASession()
    {
        EmergencyController.Handler = null;
        Assert.False(EmergencyController.IsArmed);
        EmergencyController.Fire("no session");
    }

    [Fact]
    public void ReasonAndSourceReachTheHandler()
    {
        var calls = new List<(string, bool)>();
        EmergencyController.Handler = (reason, manual) => calls.Add((reason, manual));
        EmergencyController.Fire("watchdog");
        EmergencyController.Fire("button", manual: true);
        Assert.Equal([("watchdog", false), ("button", true)], calls);
    }

    [Fact]
    public void ATriggerDuringARunIsIgnoredAndAFailedRunDoesNotLockTheButton()
    {
        int runs = 0;
        EmergencyController.Handler = (_, _) =>
        {
            runs++;
            EmergencyController.Fire("nested");
            throw new InvalidOperationException();
        };
        Assert.Throws<InvalidOperationException>(() => EmergencyController.Fire("first"));
        Assert.Throws<InvalidOperationException>(() => EmergencyController.Fire("second"));
        Assert.Equal(2, runs);
    }
}
