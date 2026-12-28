using System.Text;
using MiniLauncher.Services;
using Memory = MiniLauncher.Tests.FakeLuaMemory;

namespace MiniLauncher.Tests;

/// <summary>
/// How the launcher installs the room guard and reads it back. What the filters let through is tested on the real
/// liblua.dll and the game's own scripts by native/roomguard/test.c, which cannot run here: those files belong to the game.
/// </summary>
public sealed class RoomGuardTests
{
    private const RoomFilters All = RoomFilters.Commands | RoomFilters.Kicks | RoomFilters.Spam;
    private const int Flags = 52, Total = 68, FirstSlot = 88, SlotSize = 256; // as in roomguard.c
    private readonly List<string> _log = [];
    private readonly View _view = new();

    private sealed class View : ISessionView
    {
        public readonly List<string> Warnings = [];
        public void ShowLaunchStatus(string? status) { }
        public void OnGameStarted() { }
        public void OnGameExited(SessionResult result) { }
        public void Warn(string text) => Warnings.Add(text);
        public void PresentEmergency(EmergencyReport report, bool manual) { }
    }

    private SessionContext Context() => new("/game/MiniGameApp.exe", "",
        new LaunchOptions(Strict: false, NetFilter: true, KillSwitch: true, BlockTelemetry: true), _view,
        (kind, message) => _log.Add($"{kind} {message}"));

    private static RoomGuard Place(Memory memory, RoomFilters filters = All) =>
        RoomGuard.Place(memory, Memory.Base, LoadGuard.ModuleSha256, filters);

    private static uint Room(Memory memory) => memory.Allocated[2]; // after the script and the senders

    /// <summary>What the script does in the game when it reports something.</summary>
    private static void Report(Memory memory, uint number, string line)
    {
        uint slot = Room(memory) + FirstSlot + (number - 1) % 64 * SlotSize;
        byte[] text = Encoding.UTF8.GetBytes(line);
        memory.Write(slot + 8, text);
        memory.Write(slot + 4, BitConverter.GetBytes(text.Length));
        memory.Write(slot, BitConverter.GetBytes(number));
        memory.Write(Room(memory) + Total, BitConverter.GetBytes(number));
    }

    [Fact]
    public void PlacingItChangesNothingTheGameRuns()
    {
        var memory = new Memory();
        var guard = Place(memory);
        Assert.Empty(memory.Patches);
        Assert.Equal([guard.Entry], memory.Executable);
        Assert.Equal((uint)All, BitConverter.ToUInt32(memory.Read(Room(memory) + Flags, 4)));
        Assert.Equal(Memory.Real, BitConverter.ToUInt32(memory.Read(Room(memory), 4)));
        Assert.Equal(memory.Allocated[0], BitConverter.ToUInt32(memory.Read(Room(memory) + 44, 4)));
        byte[] code = memory.Read(guard.Entry, 1024);
        Assert.True(code.AsSpan().IndexOf(BitConverter.GetBytes(Room(memory))) >= 0);
        Assert.Equal(-1, code.AsSpan().IndexOf(BitConverter.GetBytes(0x5AFE0004)));
    }

    [Fact]
    public void AutoKickCarriesItsLimitAndNeedsTheCommandFilter()
    {
        var memory = new Memory();
        var guard = Place(memory);
        uint Written() => BitConverter.ToUInt32(memory.Read(Room(memory) + Flags, 4));
        guard.SetFilters(RoomFilters.Commands | RoomFilters.AutoKick, 20);
        Assert.Equal(9u + (20 << 8), Written());
        guard.SetFilters(RoomFilters.Commands | RoomFilters.AutoKick, 50);
        Assert.Equal(9u + (50 << 8), Written());
        guard.SetFilters(RoomFilters.Kicks | RoomFilters.AutoKick, 50);
        Assert.Equal(2u, Written());
        guard.SetFilters(RoomFilters.Commands, 50);
        Assert.Equal(1u, Written());
    }

    [Fact]
    public void TheSenderCheckFollowsTheAutoKickSwitch()
    {
        var memory = new Memory();
        var filters = RoomFilters.Commands;
        using var layer = new LoadGuardLayer(_ => memory,
            path => path == SenderCheck.Module ? SenderCheck.ModuleSha256 : LoadGuard.ModuleSha256,
            roomFilters: () => filters, codeGuard: false, kickAfter: () => 20);
        byte[] original = memory.Read(Memory.EngineSite, 5);
        var context = Context();
        memory.EngineLoaded = true;
        layer.Step(context, [7]);
        layer.Step(context, [7]);
        Assert.Equal(original, memory.Read(Memory.EngineSite, 5));

        filters |= RoomFilters.AutoKick;
        memory.EngineLoaded = false; // the game loads it later than liblua.dll
        layer.Step(context, [7]);
        Assert.Equal(original, memory.Read(Memory.EngineSite, 5));
        memory.EngineLoaded = true;
        layer.Step(context, [7]);
        uint block = memory.Executable[^1];
        Assert.Equal(GameCode.Call(Memory.EngineSite, block), memory.Read(Memory.EngineSite, 5));
        byte[] code = memory.Read(block, 512), senders = memory.Read(Room(memory) + 40, 4);
        Assert.True(code.AsSpan().IndexOf(senders) >= 0);
        Assert.True(code.AsSpan().IndexOf(BitConverter.GetBytes(Memory.EngineBase + SenderCheck.OnProcessMsg)) >= 0);

        filters = RoomFilters.Commands;
        layer.Step(context, [7]);
        Assert.Equal(original, memory.Read(Memory.EngineSite, 5));
        Assert.Empty(_view.Warnings);
    }

    [Fact]
    public void AnUnknownEngineIsLeftAloneAndTheRestKeepsWorking()
    {
        var memory = new Memory { EngineLoaded = true };
        using var layer = new LoadGuardLayer(_ => memory, _ => LoadGuard.ModuleSha256,
            roomFilters: () => RoomFilters.Commands | RoomFilters.AutoKick, codeGuard: false, kickAfter: () => 20);
        var context = Context();
        byte[] original = memory.Read(Memory.EngineSite, 5);
        for (int i = 0; i < 3; i++) layer.Step(context, [7]);
        Assert.Equal(original, memory.Read(Memory.EngineSite, 5));
        Assert.Single(_view.Warnings);
        Report(memory, 1, "command\tworld.spawnProjectile\t1000000333\t1");
        layer.Step(context, [7]);
        Assert.Contains(_log, l => l.Contains("ROOM COMMAND REFUSED"));
    }

    [Fact]
    public void AloneItTakesTheCallItself()
    {
        var memory = new Memory();
        var guard = Place(memory);
        guard.Redirect(Memory.Base);
        Assert.Equal([(Memory.Site + 1, 4)], memory.Patches);
        Assert.Equal(guard.Entry, memory.CallTarget);
        Assert.True(guard.IsInPlace());
        memory.Write(Memory.Site + 1, [0x53, 0xF1, 0xFF, 0xFF]);
        Assert.False(guard.IsInPlace());
    }

    [Fact]
    public void WithTheCodeGuardItComesSecond()
    {
        var memory = new Memory();
        var guard = Place(memory);
        LoadGuard.Install(memory, Memory.Base, LoadGuard.ModuleSha256, allowGameFix: true, guard.Entry);
        Assert.Single(memory.Patches);
        Assert.NotEqual(guard.Entry, memory.CallTarget);
        byte[] code = memory.Read(memory.CallTarget, 4096);
        Assert.True(code.AsSpan().IndexOf(BitConverter.GetBytes(guard.Entry)) >= 0);
        Assert.Equal(-1, code.AsSpan().IndexOf(BitConverter.GetBytes(Memory.Real)));
        Assert.True(guard.IsInPlace());
    }

    [Fact]
    public void AnUnknownOrChangedLibraryIsLeftAlone()
    {
        var memory = new Memory();
        Assert.Throws<InvalidOperationException>(() => RoomGuard.Place(memory, Memory.Base, new string('0', 64), All));
        memory.Write(Memory.Site + 1, [1, 2, 3, 4]);
        Assert.Throws<InvalidOperationException>(() => Place(memory));
        Assert.Empty(memory.Allocated);
        Assert.Empty(memory.Patches);
    }

    [Fact]
    public void ReportsEachLineOnceAndKeepsItOnOneLine()
    {
        var memory = new Memory();
        var guard = Place(memory);
        Assert.Empty(guard.TakeEvents());
        Report(memory, 1, "command\tworld.spawnProjectile\t1000000333\t1");
        Report(memory, 2, "not a report");
        Report(memory, 3, "error\tevents\tbad\r\nthing\t1");
        Assert.Equal([new("command", "world.spawnProjectile", "1000000333", 1), new("error", "events", "bad  thing", 1)],
            guard.TakeEvents());
        Assert.Empty(guard.TakeEvents());
        for (uint i = 4; i <= 103; i++) Report(memory, i, $"kick\tgm.kick\t{i}\t1");
        Assert.Equal(Enumerable.Range(40, 64).Select(i => $"{i}"), guard.TakeEvents().Select(e => e.Detail));
    }

    [Fact]
    public void NothingIsInstalledWhileEverySwitchIsOff()
    {
        var memory = new Memory();
        using var layer = new LoadGuardLayer(_ => memory, _ => LoadGuard.ModuleSha256,
            roomFilters: () => RoomFilters.None, codeGuard: false);
        layer.Step(Context(), [7]);
        Assert.Empty(memory.Allocated);
        Assert.Empty(memory.Patches);
        Assert.Empty(_view.Warnings);
    }

    [Fact]
    public void TheLayerFollowsTheSwitchesDuringPlayAndLogsWhatIsRefused()
    {
        var memory = new Memory();
        var filters = RoomFilters.Kicks;
        using var layer = new LoadGuardLayer(_ => memory, _ => LoadGuard.ModuleSha256, roomFilters: () => filters, codeGuard: false);
        var context = Context();
        layer.Step(context, [7]);
        Assert.Single(memory.Patches);
        Assert.DoesNotContain(_log, l => l.Contains("Code guard"));

        Report(memory, 1, "ready\tevents\t\t0");
        Report(memory, 2, "ready\tevents\t\t1");
        Report(memory, 3, "kick\tgm.kick\t1000000333\t1");
        Report(memory, 4, "kick\tgm.kick\t1000000333\t250");
        Report(memory, 5, "command\tMULTI_MAP_TELEPORT_TOHOST\t?\t1");
        Report(memory, 6, "spam\tteamservice.notifyMember\t1000000333\t1");
        Report(memory, 7, "item\titem 15056 x999, no order\t1000000333\t1");
        Report(memory, 8, "trace\treceived chat.sendChat, by no Lua code, data x\t1000000333\t1");
        Report(memory, 9, "autokick\tkicked, 25 refused commands\t1000000333\t1");
        filters = RoomFilters.None;
        layer.Step(context, [7]);
        Assert.Equal(0u, BitConverter.ToUInt32(memory.Read(Room(memory) + Flags, 4)));
        Assert.Single(_log, l => l.StartsWith("Protection") && l.Contains("watching the game's events"));
        Assert.Contains("Attack FORGED KICK REFUSED: gm.kick, from Mini ID 1000000333", _log);
        Assert.Contains("Attack FORGED KICK REFUSED: gm.kick, from Mini ID 1000000333, 250 times so far", _log);
        Assert.Contains("Attack ROOM COMMAND REFUSED: MULTI_MAP_TELEPORT_TOHOST, sender unknown", _log);
        Assert.Contains("Protection Room guard let a shop item through: item 15056 x999, no order, for Mini ID 1000000333", _log);
        Assert.Contains("Warning Room guard trace: received chat.sendChat, by no Lua code, data x (sender 1000000333)", _log);
        Assert.Contains("Attack AUTO-KICK: kicked, 25 refused commands, Mini ID 1000000333", _log);
        Assert.Contains(_log, l => l.StartsWith("Warning Room guard dropped a notice: teamservice.notifyMember"));
        Assert.Empty(_view.Warnings);
    }

    [Fact]
    public void TheLayerSaysSoWhenItCannotProtect()
    {
        using var layer = new LoadGuardLayer(_ => new Memory(), _ => "other", roomFilters: () => All, codeGuard: false);
        var context = Context();
        layer.Step(context, [7]);
        layer.Step(context, [7]);
        Assert.Single(_view.Warnings);
        Assert.Contains(_log, l => l.StartsWith("Warning Room guard is NOT protecting"));
        Assert.DoesNotContain(_log, l => l.Contains("Code guard"));
    }
}
