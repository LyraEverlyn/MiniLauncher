using MiniLauncher.Services;

namespace MiniLauncher.Tests;

public sealed class LoadCounterTests
{
    private readonly List<string> _log = [];
    private DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(1798500000);

    private LoadCounter New() => new((_, line) => _log.Add(line), () => _now);

    private static GameRequest Profile(string player, string account = "1000") => GameRequest.Read("h", 80,
        $"/miniw/profile?act=getProfile&op_uin={player}&s2t=1798499930&uin={account}");

    [Fact]
    public void ProfileLoadsAreCountedByResultSpeedAndPlayer()
    {
        var loads = New();
        loads.Add(Profile("1000"), failed: true);
        loads.Add(Profile("2000"), failed: true);
        loads.Add(Profile("2000"), failed: false);
        _now = _now.AddSeconds(3);
        loads.Add(Profile("3000"), failed: false);
        Assert.Equal(["The game is using an account"], _log);
        _now = _now.AddSeconds(8);
        loads.Add(GameRequest.Read("h", 80, "/other"), failed: false);
        Assert.StartsWith("LOADS from ", _log[1]);
        Assert.EndsWith(" h:80/miniw/profile act=getProfile: 2 ok, 2 failed, at most 3 answered in one second, " +
            "login ticket dated 0 h 1 min 10 s ago; failed for 2 player(s), of whom 1 also loaded, own profile among them", _log[1]);
        loads.Flush();
        Assert.Equal(2, _log.Count);
        Assert.DoesNotContain(_log, l => l.Contains("2000") || l.Contains("1000"));
    }

    [Fact]
    public void AnotherAccountIsNotedOnceWithoutItsId()
    {
        var loads = New();
        loads.Add(Profile("5", "1000"), false);
        loads.Add(Profile("5", "1001"), false);
        loads.Add(Profile("5", "1001"), false);
        Assert.Equal(["The game is using an account", "The game changed to another account"], _log);
    }

    [Fact]
    public void RoomListsAreCountedAndOtherPagesAreNot()
    {
        var loads = New();
        loads.Add(GameRequest.Read("h", 80, "/server/room?cmd=get_map_room_list"), false);
        loads.Add(GameRequest.Read("h", 80, "/miniw/map?act=x"), true);
        loads.Flush();
        Assert.Contains("/server/room cmd=get_map_room_list: 1 ok, 0 failed", Assert.Single(_log));
    }
}
