using MiniLauncher.Services;

namespace MiniLauncher.Tests;

public sealed class QuarantineTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("quar").FullName;
    private readonly List<string> _cleanup = [];

    public void Dispose()
    {
        foreach (string f in _cleanup) { try { File.Delete(f); } catch { } }
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void MovesTheFileOutOfItsFolderButKeepsIt()
    {
        string victim = Path.Combine(_dir, "dropped.exe");
        File.WriteAllText(victim, "payload");

        string? dest = Quarantine.Isolate(victim, (_, _) => { });

        Assert.NotNull(dest);
        _cleanup.Add(dest!);
        Assert.False(File.Exists(victim));           // gone from the game folder
        Assert.True(File.Exists(dest));              // but preserved for review
        Assert.StartsWith(Quarantine.Dir, dest!);    // now under the quarantine folder
        Assert.EndsWith(".quarantine", dest!);       // and renamed so it will not run
        Assert.Equal("payload", File.ReadAllText(dest!));
    }

    [Fact]
    public void ReturnsNullWhenTheFileIsAlreadyGone()
    {
        string missing = Path.Combine(_dir, "nope.exe");
        Assert.Null(Quarantine.Isolate(missing, (_, _) => { }));
    }
}
