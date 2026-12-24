using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MiniLauncher.Services;
using Xunit.Abstractions;

namespace MiniLauncher.Tests;

/// <summary>
/// Runs the real Windows firewall filters and connection table on loopback, with a copy of curl.exe as the game.
/// Needs Windows and administrator rights (GitHub's runner has both); elsewhere the tests only say they were skipped.
/// </summary>
public sealed class WindowsNetworkTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir = Directory.CreateTempSubdirectory("wfp").FullName;
    private readonly bool _canRun = OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly TcpListener _other = new(IPAddress.Loopback, 0);

    public WindowsNetworkTests(ITestOutputHelper output)
    {
        _output = output;
        _listener.Start();
        _other.Start();
        if (!_canRun) { output.WriteLine("SKIPPED: needs Windows and administrator rights"); return; }
        File.Copy(Path.Combine(Environment.SystemDirectory, "curl.exe"), Game);
        File.Copy(Path.Combine(Environment.SystemDirectory, "curl.exe"), Bystander);
    }

    public void Dispose()
    {
        _listener.Dispose();
        _other.Dispose();
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private string Game => Path.Combine(_dir, "MiniGameApp.exe");
    private string Bystander => Path.Combine(_dir, "bystander.exe");
    private static int PortOf(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    // True when a TCP connection was made; the listener never answers, so curl then times out.
    private static bool Reaches(string exe, TcpListener listener)
    {
        var info = new ProcessStartInfo(exe) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (string a in new[] { "-s", "-o", "NUL", "--noproxy", "*", "--connect-timeout", "2", "-m", "3",
                                     "-w", "%{num_connects}", $"http://127.0.0.1:{PortOf(listener)}/" })
            info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        string connects = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return connects.Trim() == "1";
    }

    [Fact]
    public void TheInvitePortBlockRefusesOnlyThatPortAndOnlyTheGame()
    {
        if (!_canRun) return;
        Assert.True(Reaches(Game, _listener));
        using (var firewall = InviteGatewayFirewall.TryStart([Game], [PortOf(_listener)], (_, m) => _output.WriteLine(m)))
        {
            Assert.NotNull(firewall);
            Assert.False(Reaches(Game, _listener));
            Assert.True(Reaches(Game, _other));
            Assert.True(Reaches(Bystander, _listener));
        }
        Assert.True(Reaches(Game, _listener));
    }

    [Fact]
    public async Task TheStrictFirewallPermitsListedRangesAndReportsTheRest()
    {
        if (!_canRun) return;
        using (new GameFirewall([Game], [IpRange.ParseCidr("127.0.0.0/8")]))
            Assert.True(Reaches(Game, _listener));

        var blocked = new ConcurrentBag<string>();
        using (new GameFirewall([Game], [IpRange.ParseCidr("203.0.113.0/24")], blocked.Add))
        {
            Assert.False(Reaches(Game, _listener));
            Assert.True(Reaches(Bystander, _listener));
            for (int i = 0; i < 50 && blocked.IsEmpty; i++) await Task.Delay(100);
        }
        Assert.Contains($"tcp 127.0.0.1:{PortOf(_listener)} MiniGameApp.exe", blocked, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheEmergencyCutLeavesNothingOpen()
    {
        if (!_canRun) return;
        using (new GameFirewall([Game], [IpRange.ParseCidr("127.0.0.0/8")], _output.WriteLine, blockAll: true))
            Assert.False(Reaches(Game, _listener));
        Assert.True(Reaches(Game, _listener));
    }

    [Fact]
    public void AnEmptyAllowListIsRefusedInsteadOfOpeningEverything()
    {
        if (!_canRun) return;
        Assert.Throws<ArgumentException>(() => new GameFirewall([Game], []));
        Assert.Throws<ArgumentException>(() => new GameFirewall([], [IpRange.ParseCidr("127.0.0.0/8")]));
    }

    [Fact]
    public async Task AConnectionIsFoundInTheTableAndCanBeCut()
    {
        if (!_canRun) return;
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, PortOf(_listener));
        using var server = await _listener.AcceptTcpClientAsync();

        var row = Assert.Single(TcpTable.Read(), r => r.OwningPid == Environment.ProcessId
            && r.Remote.Equals(_listener.LocalEndpoint) && r.State == TcpTable.StateEstablished);
        Assert.Equal(client.Client.LocalEndPoint, row.Local);
        Assert.Contains(SystemSnapshot.TcpConnections([Environment.ProcessId]),
            l => l.StartsWith($"tcp {row.Local} -> {row.Remote} state=5 pid={Environment.ProcessId} "));

        Assert.Equal(0u, TcpTable.Abort(row));
        await Assert.ThrowsAsync<IOException>(async () =>
            await client.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void AProcessIdLeadsToItsProgram()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(Environment.ProcessPath, ProcessImage.PathOf((uint)Environment.ProcessId), ignoreCase: true);
    }
}
