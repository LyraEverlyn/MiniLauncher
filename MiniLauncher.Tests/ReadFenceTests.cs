using System.Security.AccessControl;
using System.Security.Principal;
using MiniLauncher.Services;
using Xunit.Abstractions;

namespace MiniLauncher.Tests;

/// <summary>A made-up user folder, with a copy of cmd.exe as the game trying to read it.</summary>
[Collection("Emergency controller")] // the layer test uses a saved setting and a real session
public sealed class ReadFenceTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root = Directory.CreateTempSubdirectory("fence").FullName;
    private readonly string _game;
    private readonly List<string> _log = [];

    public ReadFenceTests(ITestOutputHelper output)
    {
        _output = output;
        _game = Folder(@"C\Users\Me\AppData\Roaming\miniworldOverseasgame");
        Write(@"C\Users\Me\AppData\Roaming\miniworddata410\save.txt");
        Write(@"C\Users\Me\AppData\Roaming\miniworldgameguan110\a.txt");
        Write(@"C\Users\Me\AppData\Roaming\discord\deep\er\token.txt");
        Write(@"C\Users\Me\AppData\Roaming\loose.txt");
        Write(@"C\Users\Me\AppData\Local\Google\Chrome\Login Data");
        Write(@"C\Users\Me\AppData\Local\miniworld\x.txt");
        Write(@"C\Users\Me\AppData\LocalLow\x.txt");
        Write(@"C\Users\Me\Documents\letter.txt");
        Write(@"C\Users\Me\.ssh\id_rsa");
        Write(@"C\Windows\win.ini");
        Write(@"C\Program Files\app.txt");
        Write(@"C\VPN Config\vpn.txt");
        Write(@"F\Private IMG\photo.txt");
        Write(@"F\Program Files\ModifiableWindowsApps\x.txt");
        Write(@"F\miniworddata410\copy.txt");
        if (OperatingSystem.IsWindows())
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(_game, GameLaunch.Executable));
    }

    public void Dispose()
    {
        for (int i = 0; ; i++)
        {
            try { Directory.Delete(_root, true); return; }
            catch (Exception) when (i < 20) { Thread.Sleep(100); }
        }
    }

    private string At(string path) => Path.Combine(_root, path.Replace('\\', Path.DirectorySeparatorChar));
    private string Folder(string path) => Directory.CreateDirectory(At(path)).FullName;
    private void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(path))!);
        File.WriteAllText(At(path), "content");
    }
    private void Log(LogKind kind, string message)
    {
        lock (_log) _log.Add($"{kind} {message}");
        _output.WriteLine(message);
    }

    private PrivateFolders Folders() => new(At(@"C\Users\Me"), At(@"C\Users\Me\AppData\Roaming"),
        At(@"C\Users\Me\AppData\Local"), At("C"), [At("F")], [_game]);

    private static readonly string[] Personal =
    [
        @"C\Users\Me\AppData\Local", @"C\Users\Me\AppData\LocalLow", @"C\Users\Me\AppData\Roaming\discord",
        @"C\Users\Me\AppData\Roaming\loose.txt", @"C\Users\Me\Documents", @"C\Users\Me\.ssh",
    ];

    [Fact]
    public void EverythingButMiniWorldAndWindowsIsPrivate()
    {
        Assert.Equal(Personal.Select(At).Order(), Folders().Personal().Order());
        Assert.Equal(new[] { At("F"), At(@"C\VPN Config"), At(@"F\Private IMG") }.Order(), Folders().Elsewhere().Order());
        Assert.Equal(new[] { "miniworddata410", "miniworldOverseasgame", "miniworldgameguan110" }.Order(),
            Folders().Readable().Select(Path.GetFileName).Order());
    }

    [Fact]
    public void AFolderThatHoldsAKeptOneIsNeverListed()
    {
        var folders = new PrivateFolders(At(@"C\Users\Me"), At(@"C\Users\Me\AppData\Roaming"),
            At(@"C\Users\Me\AppData\Local"), At("C"), [At("F")], [At(@"F\Private IMG\Game")]);
        Assert.DoesNotContain(At(@"F\Private IMG"), folders.Elsewhere());
        Assert.Contains(At(@"C\Users\Me\Documents"), folders.Personal());
    }

    /// <summary>Runs a session in which the game tries each file by its full path; returns those it could read.</summary>
    private async Task<string[]> FilesTheGameReads(bool on, View view)
    {
        bool saved = LockdownSettings.ReadFenceOn;
        LockdownSettings.ReadFenceOn = on;
        try
        {
            IntegrityLabeler.Set(_game, "(OI)(CI)L", Log); // so that the Low game can write its answer
            string[] files = Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
                .Where(f => !f.StartsWith(_game, StringComparison.OrdinalIgnoreCase)).ToArray();
            string script = Path.Combine(_game, "try.cmd"), answer = Path.Combine(_game, "answer.txt");
            File.WriteAllLines(script, files.Select(f => $"@type \"{f}\" >nul 2>nul && echo {f}>>answer.txt")
                .Append("@echo done>>answer.txt"));
            File.Delete(answer);
            var context = new SessionContext(Path.Combine(_game, GameLaunch.Executable), $"/d /c \"{script}\"",
                new LaunchOptions(Strict: true, NetFilter: false, KillSwitch: true, BlockTelemetry: true), view, Log);
            await new GameSession([new ReadFenceLayer(_ => Folders()), new GameLayer((_, _) => { })])
                .RunAsync(context).WaitAsync(TimeSpan.FromSeconds(60));
            string[] lines = File.ReadAllLines(answer);
            Assert.Equal("done", lines[^1]);
            return [.. lines[..^1].Select(l => Path.GetRelativePath(_root, l)).Order()];
        }
        finally { LockdownSettings.ReadFenceOn = saved; }
    }

    [Fact]
    public async Task TheGameReadsOnlyItsOwnFoldersAndEveryoneElseReadsAll()
    {
        if (!OperatingSystem.IsWindows()) return;
        string[] all = [.. Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
            .Where(f => !f.StartsWith(_game)).Select(f => Path.GetRelativePath(_root, f)).Order()];
        // Real Windows folders are open to every user, unlike the made-up ones in this test's folder.
        foreach (string folder in new[] { @"C\Windows", @"C\Program Files" }) OpenToEveryUser(At(folder));

        var view = new View();
        Assert.Equal(all, await FilesTheGameReads(on: false, view)); // the hole is real
        Assert.DoesNotContain(_log, l => l.Contains("read fence"));

        Assert.Equal(new[]
        {
            @"C\Program Files\app.txt", @"C\Users\Me\AppData\Roaming\miniworddata410\save.txt",
            @"C\Users\Me\AppData\Roaming\miniworldgameguan110\a.txt", @"C\Windows\win.ini",
        }.Order(), await FilesTheGameReads(on: true, view));
        Assert.Contains(_log, l => l.Contains("6 of 6 personal") && l.Contains("3 of 3 on other drives hidden"));
        Assert.Empty(view.Warnings);
        Assert.DoesNotContain(Folders().Personal().Concat(Folders().Elsewhere()).Concat(Folders().Landmarks()), GameReadFence.HasEntry);

        // This process stands for the browser: same user, no mark. And the switch can be turned off again.
        Assert.Equal("content", File.ReadAllText(At(@"C\Users\Me\AppData\Local\Google\Chrome\Login Data")));
        Assert.Equal(all, await FilesTheGameReads(on: false, view));
    }

    private static void OpenToEveryUser(string folder)
    {
        var info = new DirectoryInfo(folder);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    [Fact]
    public void AFolderOpenToEveryUserIsReportedAndOneOnAnotherDriveIsHidden()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var token = FencedToken.Create(low: true, Log);
        string shared = At(@"C\Users\Me\Documents"), drive = At(@"F\Private IMG");
        Assert.Null(GameReadFence.FindLeak(token, shared));
        OpenToEveryUser(shared);
        OpenToEveryUser(drive);
        Assert.Equal("the folder can be listed", GameReadFence.FindLeak(token, shared));
        GameReadFence.Hide(shared);
        Assert.Contains("letter.txt can be opened", GameReadFence.FindLeak(token, shared)); // hidden is not closed
        Assert.False(GameReadFence.IsHidden(token, drive));
        GameReadFence.Hide(drive);
        Assert.True(GameReadFence.IsHidden(token, drive));
        Assert.DoesNotContain(_log, l => l.Contains("could not lower"));
    }

    [Fact]
    public void WhatIsMovedIntoAGameFolderBecomesReadableOnTheNextLaunch()
    {
        if (!OperatingSystem.IsWindows()) return;
        string data = At(@"C\Users\Me\AppData\Roaming\miniworddata410");
        Assert.True(GameReadFence.Allow(data));
        Assert.False(GameReadFence.Allow(data));
        Assert.Equal(0, GameReadFence.AllowMovedIn(data));

        Write(@"C\Users\Me\Documents\map\deep\a.txt");
        Directory.Move(At(@"C\Users\Me\Documents\map"), Path.Combine(data, "map"));
        File.Move(At(@"C\Users\Me\Documents\letter.txt"), Path.Combine(data, "letter.txt"));
        string[] moved = [Path.Combine(data, "letter.txt"), Path.Combine(data, "map", "deep", "a.txt")];
        using var token = FencedToken.Create(low: true, Log);
        Assert.All(moved, f => Assert.True(GameReadFence.IsHidden(token, f)));
        Assert.True(GameReadFence.AllowMovedIn(data) > 0);
        Assert.All(moved, f => Assert.False(GameReadFence.IsHidden(token, f)));
        Assert.Equal(0, GameReadFence.AllowMovedIn(data));
    }

    // Changing Documents or Pictures makes Windows Defender's Controlled folder access warn the player at every launch.
    [Fact]
    public async Task PersonalFoldersAreClosedWithoutBeingChanged()
    {
        if (!OperatingSystem.IsWindows()) return;
        bool saved = LockdownSettings.ReadFenceOn;
        LockdownSettings.ReadFenceOn = true;
        try
        {
            var context = new SessionContext(Path.Combine(_game, GameLaunch.Executable), "",
                new LaunchOptions(true, false, true, true), new View(), Log);
            using var layer = new ReadFenceLayer(_ => Folders());
            await layer.StartAsync(context);
            Assert.True(context.ReadFence);
            Assert.DoesNotContain(Folders().Personal().Except(Folders().Landmarks()), GameReadFence.HasEntry);
            Assert.Contains(_log, l => l.Contains("6 of 6 personal"));
        }
        finally { LockdownSettings.ReadFenceOn = saved; }
    }

    [Fact]
    public void HidingAndResettingLeavesThePermissionsAsTheyWere()
    {
        if (!OperatingSystem.IsWindows()) return;
        string letter = At(@"C\Users\Me\Documents\letter.txt");
        foreach (string path in new[] { At(@"C\Users\Me\Documents"), At(@"C\Users\Me\AppData\Roaming\loose.txt") })
        {
            string before = Permissions(path), child = Permissions(letter);
            GameReadFence.Hide(path);
            string once = Permissions(path);
            GameReadFence.Hide(path);
            Assert.Equal(once, Permissions(path));
            Assert.True(GameReadFence.HasEntry(path));
            Assert.Equal(child, Permissions(letter));
            GameReadFence.Reset(path);
            Assert.False(GameReadFence.HasEntry(path));
            Assert.Equal(before, Permissions(path));
        }

        static string Permissions(string path) =>
            new FileSecurity(path, AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access);
    }

    [Fact]
    public async Task AGameThatCouldNotReadItsOwnFolderStartsWithoutTheFence()
    {
        if (!OperatingSystem.IsWindows()) return;
        bool saved = LockdownSettings.ReadFenceOn;
        LockdownSettings.ReadFenceOn = true;
        try
        {
            GameReadFence.Hide(_game); // stays in force next to the permission the layer adds
            var view = new View();
            var context = new SessionContext(Path.Combine(_game, GameLaunch.Executable), "",
                new LaunchOptions(true, false, true, true), view, Log);
            using var layer = new ReadFenceLayer(_ => Folders());
            await layer.StartAsync(context);
            Assert.False(context.ReadFence);
            Assert.Single(view.Warnings);
            Assert.DoesNotContain(Folders().Personal(), GameReadFence.HasEntry);
        }
        finally { LockdownSettings.ReadFenceOn = saved; }
    }

    // What a game needs from Windows, tried from a process that has the fenced token. Windows' own HTTPS (schannel) is
    // left out because it refuses every restricted token; the game brings OpenSSL and uses Windows for plain HTTP only.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowsItselfStillWorksForTheGame(bool fenced)
    {
        if (!OperatingSystem.IsWindows()) return;
        IntegrityLabeler.Set(_game, "(OI)(CI)L", Log);
        GameReadFence.Allow(_game);
        for (var up = Directory.GetParent(_game); up?.Parent != null; up = up.Parent)
            try { GameReadFence.ShowExistence(up.FullName); } catch (System.ComponentModel.Win32Exception) { } // C:\Users is Windows' own
        File.WriteAllText(Path.Combine(_game, "t.ps1"), """
            $ssl = 'C:\Program Files\OpenSSL\bin\openssl.exe'
            function T($n, $b) { try { $r = & $b; "$n ok $r" } catch { "$n FAIL $($_.Exception.Message)" } }
            T nul { [IO.File]::Exists('nul'); cmd /c 'echo x>nul' }
            T pipe { (New-Object IO.Pipes.NamedPipeServerStream ([guid]::NewGuid().ToString())).Dispose() }
            T mutex { (New-Object Threading.Mutex $false, 'Local\fence-test').Dispose() }
            T socket { $l = New-Object Net.Sockets.TcpListener ([Net.IPAddress]::Loopback), 0; $l.Start()
                       (New-Object Net.Sockets.TcpClient '127.0.0.1', $l.LocalEndpoint.Port).Connected }
            T dns { [Net.Dns]::GetHostAddresses('github.com').Count }
            T openssl { if (-not (Test-Path $ssl)) { return 'not installed here' }
                        if ("$('' | & $ssl s_client -connect github.com:443 2>&1)" -match 'Cipher is (?!\(NONE\))') { 'connected' } else { throw 'no connection' } }
            T wininet { $r = New-Object -ComObject MSXML2.XMLHTTP; $r.Open('GET', 'http://example.com/', $false); $r.Send(); $r.Status }
            T window { Add-Type -A System.Windows.Forms; $f = New-Object Windows.Forms.Form; $f.Show(); $f.Close() }
            T font { (New-Object Drawing.Font 'Arial', 12).Name }
            T crypto { [Security.Cryptography.SHA256]::Create().ComputeHash([byte[]](1, 2)).Length }
            T registry { (Get-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings').ValueCount -ge 0 }
            T write { Set-Content made.txt ok; Get-Content made.txt }
            """);
        string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        using var guard = GameGuard.Start(Path.Combine(_game, GameLaunch.Executable),
            $"/d /s /c \"\"{shell}\" -NoProfile -ExecutionPolicy Bypass -File t.ps1 > out.txt 2>&1\"",
            strict: false, Log, extraAllowed: [shell, cmd, @"C:\Program Files\OpenSSL\bin\openssl.exe"], deElevate: true, lowIntegrity: true, fenced: fenced);
        await guard.Completion.WaitAsync(TimeSpan.FromSeconds(90));
        string answer = File.ReadAllText(Path.Combine(_game, "out.txt"));
        _output.WriteLine(answer);
        Assert.DoesNotContain("FAIL", answer);
        Assert.Contains("wininet ok 200", answer);
        Assert.Equal(12, answer.Split('\n').Count(l => l.Contains(" ok")));
    }

    private sealed class View : ISessionView
    {
        public List<string> Warnings { get; } = [];
        public void ShowLaunchStatus(string? status) { }
        public void OnGameStarted() { }
        public void OnGameExited(SessionResult result) { }
        public void Warn(string text) => Warnings.Add(text);
        public void PresentEmergency(EmergencyReport report, bool manual) { }
    }
}
