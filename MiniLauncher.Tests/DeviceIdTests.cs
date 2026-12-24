using Microsoft.Win32;
using MiniLauncher.Services;

namespace MiniLauncher.Tests;

// Uses its own registry key and files, never the game's.
public sealed class DeviceIdTests : IDisposable
{
    private const string OldId = "WIN0123456789abcdef0123456789abcdef";

    private readonly string _folder = Directory.CreateTempSubdirectory("deviceid").FullName;
    private readonly string _key = $@"Software\MiniLauncherTests\{Guid.NewGuid():N}";
    private readonly List<string> _log = [];
    private readonly DeviceIdStore _store;
    private bool _running;

    public DeviceIdTests() => _store = new(_key, Profile);

    private string Profile => Path.Combine(_folder, "achive_profile");
    private string History => Path.Combine(_folder, "data", "history.json");
    private DeviceIdChanger Changer => new(_store, History, () => _running, (_, m) => _log.Add(m));

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_key, throwOnMissingSubKey: false);
        Directory.Delete(_folder, true);
    }

    private DeviceIdState SaveOldId()
    {
        var state = new DeviceIdState(OldId, DeviceIdFormat.EncodeProfile(OldId));
        _store.Write(state);
        return state;
    }

    [Fact]
    public void ProfileIsEncodedAsTheOfficialLauncherDoes()
    {
        // Made with the Python decoder, whose output matched a real achive_profile byte for byte.
        const string expected = "elkRdi9wLiwjaOwWdjkYdwLR4jVAyjyfN4HMp1w8HiNSaPHly4d7N1OXN7YxHPRja53idFVtCmVt";
        Assert.Equal(expected, DeviceIdFormat.EncodeProfile(OldId));
        Assert.Equal(OldId, DeviceIdFormat.DecodeProfile(expected + "\r\n"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("VVVV")]
    public void ProfileWithoutAnIdDecodesToNull(string content) => Assert.Null(DeviceIdFormat.DecodeProfile(content));

    [Fact]
    public void RandomIdsAreValidAndDiffer()
    {
        Assert.Matches("^WIN[0-9a-f]{32}$", DeviceIdFormat.NewRandom());
        Assert.NotEqual(DeviceIdFormat.NewRandom(), DeviceIdFormat.NewRandom());
    }

    [Fact]
    public void RefreshWritesTheSameNewIdToBothPlacesAndLogsItShortened()
    {
        SaveOldId();
        Changer.Refresh();

        var now = _store.Read();
        Assert.Matches("^WIN[0-9a-f]{32}$", now.Registry);
        Assert.NotEqual(OldId, now.Registry);
        Assert.Equal(now.Registry, DeviceIdFormat.DecodeProfile(now.Profile!));
        Assert.Equal(now.Registry, Changer.Current);
        Assert.DoesNotContain(now.Registry!, Assert.Single(_log));
    }

    [Fact]
    public void RestoreGoesBackOneChangeAtATime()
    {
        var first = SaveOldId();
        Changer.Refresh();
        var second = _store.Read();
        Changer.ResetToHardware();
        Assert.Equal(new DeviceIdState(null, null), _store.Read());
        Assert.Null(Changer.Current);

        Changer.Restore();
        Assert.Equal(second, _store.Read());
        Changer.Restore();
        Assert.Equal(first, _store.Read());
        Assert.False(Changer.CanRestore);
        Assert.Throws<InvalidOperationException>(Changer.Restore);
    }

    [Fact]
    public void RestoreBringsBackPlacesThatDifferedOrWereMissing()
    {
        var odd = new DeviceIdState(OldId, null);
        _store.Write(odd);
        Changer.Refresh();
        Assert.NotNull(_store.Read().Profile);
        Changer.Restore();
        Assert.Equal(odd, _store.Read());
    }

    [Fact]
    public void NothingChangesWhileTheGameRuns()
    {
        var before = SaveOldId();
        Changer.Refresh();
        Changer.Restore();
        _running = true;
        Assert.Throws<InvalidOperationException>(Changer.Refresh);
        Assert.Throws<InvalidOperationException>(Changer.ResetToHardware);
        Assert.Throws<InvalidOperationException>(Changer.Restore);
        Assert.Equal(before, _store.Read());
    }

    [Fact]
    public void AFailedWriteLeavesTheOldIdInPlace()
    {
        var before = SaveOldId();
        File.SetAttributes(Profile, FileAttributes.ReadOnly);
        try { Assert.Throws<UnauthorizedAccessException>(Changer.Refresh); }
        finally { File.SetAttributes(Profile, FileAttributes.Normal); }
        Assert.Equal(before, _store.Read());
        Assert.False(Changer.CanRestore);
    }

    [Fact]
    public void ADamagedHistoryIsNotOverwritten()
    {
        var before = SaveOldId();
        Directory.CreateDirectory(Path.GetDirectoryName(History)!);
        File.WriteAllText(History, "{damaged");
        Assert.Throws<IOException>(Changer.Refresh);
        Assert.Equal("{damaged", File.ReadAllText(History));
        Assert.Equal(before, _store.Read());
    }
}
