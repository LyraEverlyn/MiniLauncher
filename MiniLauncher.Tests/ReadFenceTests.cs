using System.Diagnostics;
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

    private static readonly string[] Private =
    [
        @"C\Users\Me\AppData\Local", @"C\Users\Me\AppData\LocalLow", @"C\Users\Me\AppData\Roaming\discord",
        @"C\Users\Me\AppData\Roaming\loose.txt", @"C\Users\Me\Documents", @"C\Users\Me\.ssh", @"C\VPN Config",
        @"F\Private IMG",
    ];

    [Fact]
    public void EverythingButMiniWorldAndWindowsIsPrivate()
    {
        Assert.Equal(Private.Select(At).Order(), Folders().Find().Order());
        Assert.Equal(new[] { "miniworddata410", "miniworldOverseasgame", "miniworldgameguan110" }.Order(),
            Folders().Readable().Select(Path.GetFileName).Order());
    }

    [Fact]
    public void AFolderThatHoldsAKeptOneIsNeverListed()
    {
        var folders = new PrivateFolders(At(@"C\Users\Me"), At(@"C\Users\Me\AppData\Roaming"),
            At(@"C\Users\Me\AppData\Local"), At("C"), [At("F")], [At(@"F\Private IMG\Game")]);
        Assert.DoesNotContain(At(@"F\Private IMG"), folders.Find());
        Assert.Contains(At(@"C\Users\Me\Documents"), folders.Find());
    }

    /// <summary>Runs the game, which tries to read each file and writes the names of those it could.</summary>
    private async Task<string[]> FilesTheGameReads(bool low)
    {
        IntegrityLabeler.Set(_game, "(OI)(CI)L", Log); // so that a Low game can write its answer
        string[] files = Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
            .Where(f => !f.StartsWith(_game, StringComparison.OrdinalIgnoreCase)).ToArray();
        string script = Path.Combine(_game, "try.cmd"), answer = Path.Combine(_game, "answer.txt");
        File.WriteAllLines(script, files.Select(f => $"@type \"{f}\" >nul 2>>errors.txt && echo {f}>>answer.txt")
            .Append("@echo done>>answer.txt"));
        File.Delete(answer);
        using var guard = GameGuard.Start(Path.Combine(_game, GameLaunch.Executable), $"/d /c \"{script}\"", strict: true, Log,
            deElevate: true, lowIntegrity: low, fenced: true);
        await guard.Completion.WaitAsync(TimeSpan.FromSeconds(60));
        string errors = Path.Combine(_game, "errors.txt");
        if (File.Exists(errors)) _output.WriteLine("DIAG errors " + File.ReadAllText(errors));
        string[] lines = File.ReadAllLines(answer);
        Assert.Equal("done", lines[^1]);
        return [.. lines[..^1].Select(l => Path.GetRelativePath(_root, l)).Order()];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the fence must not lean on Low integrity
    public async Task TheGameReadsOnlyItsOwnFoldersAndEveryoneElseReadsAll(bool low)
    {
        if (!OperatingSystem.IsWindows()) return;
        int all = Directory.GetFiles(_root, "*.*", SearchOption.AllDirectories).Length;
        string[] before = await FilesTheGameReads(low);
        Assert.Contains(@"C\Users\Me\AppData\Roaming\discord\deep\er\token.txt", before); // the hole is real

        foreach (string path in Folders().Find()) GameReadFence.Close(path);
        Write(@"C\Users\Me\Documents\added later.txt");
        Assert.Equal(new[]
        {
            @"C\Program Files\app.txt", @"C\Users\Me\AppData\Roaming\miniworddata410\save.txt",
            @"C\Users\Me\AppData\Roaming\miniworldgameguan110\a.txt", @"C\Windows\win.ini", @"F\miniworddata410\copy.txt",
        }.Order(), await FilesTheGameReads(low));

        // This process stands for the browser: same user, no mark.
        Assert.Equal("content", File.ReadAllText(At(@"C\Users\Me\AppData\Local\Google\Chrome\Login Data")));
        Assert.True(Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Length > all);

        foreach (string path in Folders().Find()) GameReadFence.Open(path);
        Assert.Equal(before.Append(@"C\Users\Me\Documents\added later.txt").Order(), await FilesTheGameReads(low));
    }

    [Fact]
    public void ClosingAndOpeningLeavesThePermissionsAsTheyWere()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (string path in new[] { At(@"C\Users\Me\Documents"), At(@"C\Users\Me\AppData\Roaming\loose.txt") })
        {
            string before = Permissions(path), child = Permissions(At(@"C\Users\Me\Documents\letter.txt"));
            GameReadFence.Close(path);
            GameReadFence.Close(path); // twice must not add a second entry
            Assert.True(GameReadFence.IsClosed(path));
            Assert.Equal(child, Permissions(At(@"C\Users\Me\Documents\letter.txt")));
            GameReadFence.Open(path);
            Assert.False(GameReadFence.IsClosed(path));
            Assert.Equal(before, Permissions(path));
        }

        static string Permissions(string path) =>
            new FileSecurity(path, AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access);
    }

    [Fact]
    public void TheCheckSeesBothAClosedAndAnOpenFolder()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var token = FencedToken.Create(low: true, Log);
        string documents = At(@"C\Users\Me\Documents"), file = At(@"C\Users\Me\AppData\Roaming\loose.txt");
        Assert.NotNull(GameReadFence.FindLeak(token, documents));
        Assert.NotNull(GameReadFence.FindLeak(token, file));
        GameReadFence.Close(documents);
        GameReadFence.Close(file);
        Assert.Null(GameReadFence.FindLeak(token, documents));
        Assert.Null(GameReadFence.FindLeak(token, file));
        Assert.True(GameReadFence.CanRead(token, _game));
        Assert.DoesNotContain(_log, l => l.Contains("could not lower"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASessionClosesTheFoldersForTheGameAndOpensThemAfterwards(bool on)
    {
        if (!OperatingSystem.IsWindows()) return;
        bool saved = LockdownSettings.ReadFenceOn;
        LockdownSettings.ReadFenceOn = on;
        try
        {
            IntegrityLabeler.Set(_game, "(OI)(CI)L", Log);
            string token = At(@"C\Users\Me\AppData\Roaming\discord\deep\er\token.txt");
            var view = new View();
            var context = new SessionContext(Path.Combine(_game, GameLaunch.Executable),
                $"/d /c \"type \"{token}\" > stolen.txt\"",
                new LaunchOptions(Strict: true, NetFilter: false, KillSwitch: true, BlockTelemetry: true), view, Log);
            await new GameSession([new ReadFenceLayer(_ => Folders()), new GameLayer((_, _) => { })])
                .RunAsync(context).WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(on ? "" : "content", File.ReadAllText(Path.Combine(_game, "stolen.txt")).Trim());
            Assert.Empty(view.Warnings);
            Assert.Equal(on, _log.Any(l => l.Contains($"refused the game {Private.Length} of {Private.Length}")));
            Assert.DoesNotContain(Folders().Find(), GameReadFence.IsClosed);
        }
        finally { LockdownSettings.ReadFenceOn = saved; }
    }

    [Fact]
    public async Task AGameThatCouldNotReadItsOwnFolderStartsWithoutTheFence()
    {
        if (!OperatingSystem.IsWindows()) return;
        bool saved = LockdownSettings.ReadFenceOn;
        LockdownSettings.ReadFenceOn = true;
        try
        {
            GameReadFence.Close(_game);
            var view = new View();
            var context = new SessionContext(Path.Combine(_game, GameLaunch.Executable), "",
                new LaunchOptions(true, false, true, true), view, Log);
            using var layer = new ReadFenceLayer(_ => Folders());
            await layer.StartAsync(context);
            Assert.False(context.ReadFence);
            Assert.Single(view.Warnings);
            Assert.DoesNotContain(Folders().Find(), GameReadFence.IsClosed);
        }
        finally { LockdownSettings.ReadFenceOn = saved; }
    }

    // On the real PC of whoever runs the tests: ordinary programs must start and work with the fenced token.
    [Theory]
    [InlineData(@"WindowsPowerShell\v1.0\powershell.exe", "-NoProfile -Command \"Add-Type -AssemblyName System.Windows.Forms; " +
        "$f = New-Object Windows.Forms.Form; $f.Show(); $f.Close(); " +
        "$null = [Security.Cryptography.RandomNumberGenerator]::Create().GetHashCode(); " +
        "$l = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0); $l.Start(); " +
        "$c = [Net.Sockets.TcpClient]::new('127.0.0.1', $l.LocalEndpoint.Port); if (-not $c.Connected) { exit 5 }; " +
        "Set-Content ok.txt ok\"")]
    public async Task WindowsSocketsAndMutexesStillWork(string program, string arguments)
    {
        if (!OperatingSystem.IsWindows()) return;
        IntegrityLabeler.Set(_game, "(OI)(CI)L", Log);
        string exe = Path.Combine(Environment.SystemDirectory, program);
        var watch = Stopwatch.StartNew();
        // cmd, as the game, starts it, so that its answer lands in the game folder.
        using var guard = GameGuard.Start(Path.Combine(_game, GameLaunch.Executable), $"/d /s /c \"\"{exe}\" {arguments} > out.txt 2>&1\"",
            strict: false, Log, extraAllowed: [exe], deElevate: true, lowIntegrity: true, fenced: true);
        await guard.Completion.WaitAsync(TimeSpan.FromSeconds(90));
        _output.WriteLine($"{watch.Elapsed}: {File.ReadAllText(Path.Combine(_game, "out.txt"))}");
        Assert.True(File.Exists(Path.Combine(_game, "ok.txt")));
    }

    private void Icacls(string args)
    {
        using var p = Process.Start(new ProcessStartInfo("icacls", args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        _output.WriteLine("DIAG icacls " + p.StandardOutput.ReadToEnd().Replace("\r\n", "\r\nDIAG   ") + p.StandardError.ReadToEnd());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Diag(int variant)
    {
        if (!OperatingSystem.IsWindows()) return;
        Icacls($"\"{_game}\" /grant *{GameReadFence.GameMark}:(OI)(CI)M");
        if (variant == 0) { Icacls(@"D:\"); Icacls(@"C:\"); Icacls(@"C:\ProgramData"); Icacls(@"C:\Windows\System32\d3d9.dll"); }
        using (var t = FencedToken.Create(true, Log, variant))
        {
            void Try(string what, Action a)
            {
                string r = "ok";
                try { WindowsIdentity.RunImpersonated(t, a); } catch (Exception e) { r = e.GetType().Name + " " + e.Message; }
                Log(LogKind.Protection, $"DIAG {variant} {what}: {r}");
            }
            Try("nul", () => new FileStream("\\\\.\\NUL", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite).Dispose());
            Try("own folder", () => Directory.GetFiles(_game));
            Try("PRIVATE local", () => Directory.GetFiles(At(@"C\Users\Me\AppData\Local")));
            Try("PRIVATE file", () => File.ReadAllText(At(@"C\Users\Me\.ssh\id_rsa")));
            Try("PRIVATE D:", () => Directory.GetFileSystemEntries(@"D:\"));
            Try("PRIVATE D: file", () => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "MiniLauncher.Tests.deps.json")));
            Try("programdata", () => Directory.GetFileSystemEntries(@"C:\ProgramData"));
            Try("program files", () => Directory.GetFileSystemEntries(@"C:\Program Files"));
            Try("hosts", () => File.ReadAllText(@"C:\Windows\System32\drivers\etc\hosts"));
            int bad = 0, n = 0; string first = "";
            WindowsIdentity.RunImpersonated(t, () =>
            {
                foreach (string f in Directory.GetFiles(@"C:\Windows\System32", "*.dll").Concat(Directory.GetFiles(@"C:\Windows\Fonts")))
                { n++; try { File.OpenRead(f).Dispose(); } catch { bad++; first = f; } }
            });
            Log(LogKind.Protection, $"DIAG {variant} system files unreadable {bad}/{n} {first}");
            Try("mutex", () => new Mutex(false, "Local\\x" + Guid.NewGuid()).Dispose());
            Try("hkcu", () => Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings")!.Dispose());
            Try("hklm", () => Microsoft.Win32.Registry.LocalMachine.OpenSubKey("SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion")!.Dispose());
            Try("pipe", () => new System.IO.Pipes.NamedPipeServerStream("x" + Guid.NewGuid()).Dispose());
        }
        IntegrityLabeler.Set(_game, "(OI)(CI)L", Log);
        File.WriteAllText(Path.Combine(_game, "t.ps1"), """
            function T($n, $b) { try { $r = & $b; "$n ok $r" } catch { "$n FAIL $($_.Exception.Message)" } }
            T dns { [Net.Dns]::GetHostAddresses('github.com').Count }
            T https { (New-Object Net.WebClient).DownloadString('https://api.github.com/zen'.Replace('api.','raw.').Replace('/zen','/')).Length }
            T forms { Add-Type -A System.Windows.Forms; $f = New-Object Windows.Forms.Form; $f.Show(); $f.Close() }
            T font { (New-Object Drawing.Font 'Arial', 12).Name }
            T wmi { (Get-WmiObject Win32_OperatingSystem).Caption }
            T crypto { [Security.Cryptography.SHA256]::Create().ComputeHash([byte[]](1,2)).Length }
            T rsa { (New-Object Security.Cryptography.RSACryptoServiceProvider 1024).KeySize }
            T appdata { [Environment]::GetFolderPath('ApplicationData') }
            T local { [Environment]::GetFolderPath('LocalApplicationData') }
            T write { Set-Content ok.txt ok }
            """);
        string ps = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        FencedToken.Variant = variant;
        try
        {
            var w = Stopwatch.StartNew();
            using var guard = GameGuard.Start(Path.Combine(_game, GameLaunch.Executable),
                $"/d /s /c \"\"{ps}\" -NoProfile -ExecutionPolicy Bypass -File t.ps1 > out.txt 2>&1\"",
                strict: false, Log, extraAllowed: [ps], deElevate: true, lowIntegrity: true, fenced: true);
            await guard.Completion.WaitAsync(TimeSpan.FromSeconds(60));
            foreach (string l in File.ReadAllLines(Path.Combine(_game, "out.txt"))) _output.WriteLine($"DIAG {variant} process {l}");
            _output.WriteLine($"DIAG {variant} took {w.Elapsed}");
        }
        catch (Exception e) { _output.WriteLine($"DIAG {variant} process died {e}"); }
        finally { FencedToken.Variant = 0; }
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
