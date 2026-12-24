using MiniLauncher.Services;

namespace MiniLauncher.Tests;

public sealed class GameManifestTests : IDisposable
{
    private readonly string _game = Directory.CreateTempSubdirectory("game").FullName;
    private readonly string _manifest = Path.Combine(Path.GetTempPath(), $"manifest_{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        try { Directory.Delete(_game, true); } catch { }
        try { File.Delete(_manifest); } catch { }
    }

    private void Write(string rel, string content)
    {
        string full = Path.Combine(_game, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    [Fact]
    public void ChangingOrRemovingTheDeviceIdFileIsNotReported()
    {
        Write("achive_profile", "one");
        Write("libiworld.dll", "binary");
        GameManifest.Generate(_game, _manifest);
        var data = GameManifest.Load(_manifest)!;
        Assert.True(data.Files.ContainsKey("achive_profile")); // as in a baseline from an earlier version

        Write("achive_profile", "another");
        Assert.True(GameManifest.Verify(_game, data).Clean);
        File.Delete(Path.Combine(_game, "achive_profile"));
        Assert.True(GameManifest.Verify(_game, data).Clean);

        File.Delete(Path.Combine(_game, "libiworld.dll"));
        Assert.Equal(["libiworld.dll"], GameManifest.Verify(_game, data).Missing);
    }

    [Fact]
    public void GenerateHashesImmutableFilesAndSkipsMutableOnes()
    {
        Write("libiworld.dll", "binary");
        Write("assets/map.pkg", "data");
        Write("GameApp.log", "chatter");            // mutable file name
        Write("logs/today.log", "more");            // mutable by extension and folder
        Write("cache/thumb.dat", "x");              // mutable folder

        int count = GameManifest.Generate(_game, _manifest);

        Assert.Equal(2, count); // only the dll and the asset
        var data = GameManifest.Load(_manifest)!;
        Assert.True(data.Files.ContainsKey("libiworld.dll"));
        Assert.True(data.Files.ContainsKey("assets/map.pkg"));
        Assert.False(data.Files.ContainsKey("GameApp.log"));
        Assert.False(data.Files.ContainsKey("logs/today.log"));
    }

    [Fact]
    public void VerifyIsCleanWhenNothingChanged()
    {
        Write("libiworld.dll", "binary");
        Write("assets/map.pkg", "data");
        GameManifest.Generate(_game, _manifest);

        var report = GameManifest.Verify(_game, GameManifest.Load(_manifest)!);
        Assert.True(report.Clean);
        Assert.Equal(2, report.Checked);
    }

    [Fact]
    public void VerifyDetectsModifiedMissingAndUnexpectedExecutables()
    {
        Write("libiworld.dll", "original");
        Write("assets/map.pkg", "data");
        GameManifest.Generate(_game, _manifest);

        File.WriteAllText(Path.Combine(_game, "libiworld.dll"), "tampered"); // modified
        File.Delete(Path.Combine(_game, "assets", "map.pkg"));               // missing
        Write("payload.exe", "evil");                                        // unexpected program
        Write("notes.txt", "harmless");                                      // new, but not executable: ignored

        var report = GameManifest.Verify(_game, GameManifest.Load(_manifest)!);
        Assert.Contains("libiworld.dll", report.Modified);
        Assert.Contains("assets/map.pkg", report.Missing);
        Assert.Contains("payload.exe", report.UnexpectedExecutables);
        Assert.False(report.Clean);
    }

    [Theory]
    [InlineData("GameApp.log", true)]
    [InlineData("logs/x.log", true)]
    [InlineData("userdefault/7265/ss/trigger/config.lua", true)] // map data folder: soft-whitelisted
    [InlineData("GPUCache/data_0", true)]                        // CEF GPU cache: runtime noise
    [InlineData("GPUCache/index", true)]
    [InlineData("MicroBrowserLog.txt", true)]                    // embedded-browser log
    [InlineData("MicroLanucherLog.txt", true)]
    [InlineData("libiworld.dll", false)]
    [InlineData("assets/map.pkg", false)]
    public void IsMutableMatchesExpected(string rel, bool expected)
    {
        Assert.Equal(expected, GameManifest.IsMutable(rel, ManifestData.DefaultMutable));
    }
}
