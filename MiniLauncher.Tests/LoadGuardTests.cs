using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using MiniLauncher.Services;

namespace MiniLauncher.Tests;

/// <summary>
/// How the launcher installs the code guard and reads it back. What the guard lets through is tested on the real
/// liblua.dll by native/loadguard/test.c, which cannot run here: that file belongs to the game.
/// </summary>
public sealed class LoadGuardTests : IDisposable
{
    private const uint Base = 0x77940000, Site = Base + 0x41C8, Real = Base + 0x3320;
    private const int SlotSize = 128 * 1024; // as in loadguard.c
    private readonly string _evidence = Directory.CreateTempSubdirectory("loadguard").FullName;
    private readonly List<string> _log = [];
    private readonly View _view = new();

    private sealed class Memory : IGameMemory
    {
        private readonly Dictionary<uint, byte> _bytes = [];
        private uint _next = 0x00500000;
        public bool Loaded = true, Disposed;
        public List<uint> Allocated { get; } = [];
        public List<uint> Executable { get; } = [];
        public List<(uint Address, int Length)> Patches { get; } = [];

        public Memory() => Write(Site, [0xE8, 0x53, 0xF1, 0xFF, 0xFF]); // as in the real file
        public (uint Base, string Path)? FindModule(string fileName) =>
            Loaded && fileName == "liblua.dll" ? (Base, "liblua.dll") : null;
        public Action<uint, int>? AfterRead;
        public byte[] Read(uint address, int length)
        {
            byte[] data = [.. Enumerable.Range(0, length).Select(i => _bytes.GetValueOrDefault(address + (uint)i))];
            AfterRead?.Invoke(address, length);
            return data;
        }
        public void Write(uint address, ReadOnlySpan<byte> data)
        {
            for (int i = 0; i < data.Length; i++) _bytes[address + (uint)i] = data[i];
        }
        public void PatchCode(uint address, ReadOnlySpan<byte> data)
        {
            Assert.NotEmpty(Executable); // the call may only be redirected to finished code
            Patches.Add((address, data.Length));
            Write(address, data);
        }
        public uint Allocate(int length) { uint at = _next; _next += 0x400000; Allocated.Add(at); return at; }
        public void MakeExecutable(uint address, int length) => Executable.Add(address);
        public void Dispose() => Disposed = true;

        public uint CallTarget => Site + 5 + BinaryPrimitives.ReadUInt32LittleEndian(Read(Site + 1, 4));

        /// <summary>What the guard does in the game when it refuses something.</summary>
        public void Refuse(uint number, string text)
        {
            uint report = Allocated[0], slot = report + 12 + (number - 1) % 16 * SlotSize;
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            Write(slot + 8, bytes.AsSpan(0, Math.Min(bytes.Length, SlotSize - 8)));
            Write(slot + 4, BitConverter.GetBytes(bytes.Length));
            Write(slot, BitConverter.GetBytes(number));
            Write(report + 4, BitConverter.GetBytes(number));
        }
    }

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
        (kind, message) => { lock (_log) _log.Add($"{kind} {message}"); });

    private static LoadGuard Install(Memory memory) => LoadGuard.Install(memory, Base, LoadGuard.ModuleSha256, allowGameFix: true);

    [Fact]
    public void InstallRedirectsOnlyTheOneCall()
    {
        var memory = new Memory();
        var guard = Install(memory);
        Assert.Equal([(Site + 1, 4)], memory.Patches);
        Assert.Equal(memory.Executable, [memory.CallTarget]);
        Assert.Equal(0xE8, memory.Read(Site, 1)[0]);
        Assert.True(guard.IsInPlace());

        byte[] code = memory.Read(memory.CallTarget, 4096);
        Assert.True(code.AsSpan().IndexOf(BitConverter.GetBytes(Real)) >= 0);
        Assert.True(code.AsSpan().IndexOf(BitConverter.GetBytes(memory.Allocated[0])) >= 0);
        Assert.Equal(-1, code.AsSpan().IndexOf(BitConverter.GetBytes(0x5AFE0001)));
        Assert.Equal(-1, code.AsSpan().IndexOf(BitConverter.GetBytes(0x5AFE0002)));
        Assert.Equal(-1, code.AsSpan().IndexOf(BitConverter.GetBytes(0x5AFE0003)));
    }

    [Fact]
    public void AnUnknownLibraryIsLeftAlone()
    {
        var memory = new Memory();
        Assert.Throws<InvalidOperationException>(() => LoadGuard.Install(memory, Base, new string('0', 64), true));
        Assert.Empty(memory.Allocated);
        Assert.Empty(memory.Patches);
    }

    [Fact]
    public void ACallThatWasAlreadyChangedIsLeftAlone()
    {
        var memory = new Memory();
        memory.Write(Site + 1, [1, 2, 3, 4]);
        Assert.Throws<InvalidOperationException>(() => Install(memory));
        Assert.Empty(memory.Patches);
    }

    [Fact]
    public void NoticesWhenTheChangeIsUndone()
    {
        var memory = new Memory();
        var guard = Install(memory);
        memory.Write(Site + 1, [0x53, 0xF1, 0xFF, 0xFF]);
        Assert.False(guard.IsInPlace());
    }

    [Fact]
    public void ReportsEachRefusalOnce()
    {
        var memory = new Memory();
        var guard = Install(memory);
        Assert.Empty(guard.TakeRefused());
        memory.Refuse(1, "do local ret =\n(function() end)()");
        memory.Refuse(2, new string('x', 5000));
        memory.Refuse(3, new string('y', 200_000));
        var refused = guard.TakeRefused();
        Assert.Equal(["do local ret =\n(function() end)()", new string('x', 5000), new string('y', SlotSize - 8)], refused.Select(r => r.Text));
        Assert.Equal(200_000, refused[2].Length);
        Assert.Empty(guard.TakeRefused());
    }

    [Fact]
    public void AFloodKeepsTheLatestSixteen()
    {
        var memory = new Memory();
        var guard = Install(memory);
        for (uint i = 1; i <= 40; i++) memory.Refuse(i, $"text {i}");
        Assert.Equal(Enumerable.Range(25, 16).Select(i => $"text {i}"), guard.TakeRefused().Select(r => r.Text));
    }

    [Fact]
    public void ARefusalStillBeingWrittenIsReadNextTime()
    {
        var memory = new Memory();
        var guard = Install(memory);
        memory.Write(memory.Allocated[0] + 4, BitConverter.GetBytes(1)); // counted, but its slot is not filled yet
        Assert.Empty(guard.TakeRefused());
        memory.Refuse(1, "late");
        Assert.Equal("late", Assert.Single(guard.TakeRefused()).Text);
    }

    [Fact]
    public void LayerWaitsForTheLibraryThenReportsAndSavesWhatWasRefused()
    {
        var memory = new Memory { Loaded = false };
        using var layer = new LoadGuardLayer(_ => memory, _ => LoadGuard.ModuleSha256, _evidence);
        var context = Context();
        layer.Step(context, [7]);
        Assert.Empty(memory.Patches);

        memory.Loaded = true;
        layer.Step(context, [7]);
        Assert.Single(memory.Patches);

        memory.Refuse(1, "do local ret =\nos.execute('calc')");
        memory.Refuse(2, "do local ret =\n{ _file_desc_ = \"version2_10\", { install = function() end } }");
        layer.Step(context, [7]);
        Assert.Contains(_log, l => l.StartsWith("Attack CODE REFUSED") && l.Contains("os.execute"));
        Assert.Contains(_log, l => l.StartsWith("Warning") && l.Contains("version2.lua"));
        Assert.Contains(Directory.GetFiles(_evidence), f => File.ReadAllText(f).Contains("os.execute"));
        Assert.Empty(_view.Warnings);

        layer.Step(context, []);
        Assert.True(memory.Disposed);
    }

    [Fact]
    public void OnlyTheApprovedCopyOfTheGamesFixIsHandedToTheGuard()
    {
        var on = new Memory();
        Install(on);
        byte[] known = on.Read(on.Allocated[1], 4 + 5440);
        Assert.Equal(5440, BitConverter.ToInt32(known));
        Assert.Equal("035799A149EFF066C43E206ECC933076B8866F1ED93A6C60B9121A3B7C3FB323",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(known.AsSpan(4))));

        var off = new Memory();
        LoadGuard.Install(off, Base, LoadGuard.ModuleSha256, allowGameFix: false);
        Assert.Equal(0, BitConverter.ToInt32(off.Read(off.Allocated[1], 4)));
    }

    [Fact]
    public void LayerSaysOnceThatTheGamesFixRanAndPointsOutAChangedOne()
    {
        var memory = new Memory();
        using var layer = new LoadGuardLayer(_ => memory, _ => LoadGuard.ModuleSha256, _evidence, () => true);
        var context = Context();
        layer.Step(context, [7]);
        memory.Write(memory.Allocated[0] + 8, BitConverter.GetBytes(1));
        layer.Step(context, [7]);
        memory.Write(memory.Allocated[0] + 8, BitConverter.GetBytes(2));
        memory.Refuse(1, "do local ret =\n{startnotice=setmetatable({}, {__index = function() end})}\nreturn ret end");
        layer.Step(context, [7]);
        Assert.Single(_log, l => l.Contains("own fix in start_announcement.lua run"));
        Assert.Contains(_log, l => l.StartsWith("Attack CODE REFUSED") && l.Contains("not the approved copy"));
    }

    [Fact]
    public void TextOverwrittenWhileItIsReadIsLeftOut()
    {
        var memory = new Memory();
        var guard = Install(memory);
        memory.Refuse(1, "old text");
        memory.AfterRead = (address, _) =>
        {
            if (address != memory.Allocated[0] + 20) return; // the first slot's text
            memory.AfterRead = null;
            memory.Refuse(17, "new text");
        };
        Assert.Empty(guard.TakeRefused());
    }

    [Theory]
    [InlineData("fail")]
    [InlineData("error:auth_fail")]
    public void AServersShortReplyIsNotAnAttack(string reply)
    {
        var memory = new Memory();
        using var layer = new LoadGuardLayer(_ => memory, _ => LoadGuard.ModuleSha256, _evidence);
        var context = Context();
        layer.Step(context, [7]);
        memory.Refuse(1, $"do local ret =\n{reply}\n\nreturn ret end");
        memory.Refuse(2, $"return {reply}");
        layer.Step(context, [7]);
        Assert.Equal(2, _log.Count(l => l.StartsWith("Warning") && l.Contains($"\"{reply}\"")));
        Assert.DoesNotContain(_log, l => l.StartsWith("Attack"));
        Assert.Empty(Directory.GetFiles(_evidence));
    }

    [Theory]
    [InlineData("do local ret =\nfail()\n\nreturn ret end")]
    [InlineData("do local ret =\nfail'x'\n\nreturn ret end")]
    [InlineData("do local ret =\nfail{}\n\nreturn ret end")]
    [InlineData("do local ret =\nfail x = 1\n\nreturn ret end")]
    [InlineData("do local ret =\na.b\n\nreturn ret end")]
    [InlineData("return fail()")]
    [InlineData("return error:auth_fail()")]
    [InlineData("fail")]
    public void AnythingMoreThanABareWordIsStillAnAttack(string text)
    {
        var memory = new Memory();
        using var layer = new LoadGuardLayer(_ => memory, _ => LoadGuard.ModuleSha256, _evidence);
        var context = Context();
        layer.Step(context, [7]);
        memory.Refuse(1, text);
        layer.Step(context, [7]);
        Assert.Contains(_log, l => l.StartsWith("Attack CODE REFUSED"));
        Assert.Equal(text, File.ReadAllText(Assert.Single(Directory.GetFiles(_evidence))));
    }

    [Fact]
    public void LayerSaysWhetherTheGameReallyUsesTheGuard()
    {
        var used = new Memory();
        var unused = new Memory();
        var context = Context();
        using (var layer = new LoadGuardLayer(pid => pid == 7 ? used : unused, _ => LoadGuard.ModuleSha256, _evidence))
        {
            layer.Step(context, [7, 8]);
            layer.Step(context, [7, 8]);
            Assert.DoesNotContain(_log, l => l.Contains("is working"));
            used.Write(used.Allocated[0], BitConverter.GetBytes(41));
            layer.Step(context, [7, 8]);
            layer.Step(context, [7, 8]);
            Assert.Single(_log, l => l.Contains("is working (pid 7)"));
            layer.Step(context, [8]); // one ends by itself, the other with the session
        }
        Assert.Single(_log, l => l.StartsWith("Protection") && l.Contains("checked 41 texts (pid 7)"));
        Assert.Single(_log, l => l.StartsWith("Warning") && l.Contains("(pid 8) but the game never"));
    }

    [Fact]
    public void LayerSaysSoOnceWhenItCannotProtect()
    {
        using var layer = new LoadGuardLayer(_ => new Memory(), _ => "other", _evidence);
        var context = Context();
        layer.Step(context, [7]);
        layer.Step(context, [7]);
        Assert.Single(_view.Warnings);
        Assert.Contains(_log, l => l.StartsWith("Warning") && l.Contains("NOT protecting"));
    }

    [Fact]
    public void WritesToARealThirtyTwoBitProcess()
    {
        string cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "cmd.exe");
        if (!OperatingSystem.IsWindows() || !File.Exists(cmd)) return;
        using var process = Process.Start(new ProcessStartInfo(cmd, "/k") { RedirectStandardInput = true, RedirectStandardOutput = true })!;
        try
        {
            using var memory = new GameMemory((uint)process.Id);
            (uint Base, string Path)? module = null;
            for (int i = 0; i < 200 && module == null; i++, Thread.Sleep(20)) module = memory.FindModule("kernel32.dll");
            Assert.NotNull(module);
            Assert.Null(memory.FindModule("liblua.dll"));
            byte[] start = memory.Read(module.Value.Base, 2);
            Assert.Equal("MZ"u8.ToArray(), start);

            uint address = memory.Allocate(8192);
            memory.Write(address, [1, 2, 3]);
            memory.MakeExecutable(address, 8192);
            memory.PatchCode(address + 1, [9]);
            Assert.Equal([1, 9, 3], memory.Read(address, 3));
        }
        finally { process.Kill(); }
    }

    public void Dispose() => Directory.Delete(_evidence, recursive: true);
}
