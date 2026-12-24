using MiniLauncher.Services;

namespace MiniLauncher.Tests;

public sealed class SystemSnapshotTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("snap").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void ChangedFilesSinceFindsOnlyFilesChangedAfterTheCutoff()
    {
        string old = Path.Combine(_dir, "old.txt");
        File.WriteAllText(old, "x");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-2));

        DateTime cutoff = DateTime.UtcNow.AddMinutes(-1);
        string recent = Path.Combine(_dir, "recent.txt");
        File.WriteAllText(recent, "y"); // written now => after cutoff

        var changed = SystemSnapshot.ChangedFilesSince([(_dir, true)], cutoff);
        Assert.Contains(changed, line => line.Contains("recent.txt"));
        Assert.DoesNotContain(changed, line => line.Contains("old.txt"));
    }

    [Fact]
    public void ChangedFilesSinceRespectsTheNonRecursiveFlag()
    {
        string sub = Path.Combine(_dir, "sub");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "deep.txt"), "z");
        File.WriteAllText(Path.Combine(_dir, "top.txt"), "z");

        DateTime cutoff = DateTime.UtcNow.AddMinutes(-5);
        var top = SystemSnapshot.ChangedFilesSince([(_dir, false)], cutoff);
        Assert.Contains(top, l => l.Contains("top.txt"));
        Assert.DoesNotContain(top, l => l.Contains("deep.txt"));
    }
}
