// Checks the strict firewall for real, without the game: a copy of curl.exe plays the game.
// Usage: FirewallSelfTest <path to MiniLauncher.exe>   (shows one administrator prompt)
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using MiniLauncher.Services;

const string Allowed = "1.1.1.1", Other = "9.9.9.9";
string dir = Directory.CreateTempSubdirectory("FirewallSelfTest").FullName;
string system = Path.Combine(Environment.SystemDirectory, "curl.exe");
string game = Path.Combine(dir, "game.exe"), bystander = Path.Combine(dir, "bystander.exe");
File.Copy(system, game);
File.Copy(system, bystander);
int failures = 0;

// Mirror the test output into the launcher's log so the live log window shows it in real time.
string logPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiniLauncher", "logs", "launcher.log");
void Tee(string msg)
{
    Console.WriteLine(msg);
    try
    {
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        File.AppendAllText(logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [SELFTEST] {msg}{Environment.NewLine}");
    }
    catch { }
}

void Check(string what, bool ok)
{
    Tee($"{(ok ? "PASS" : "FAIL")}  {what}");
    if (!ok) failures++;
}

// True when a TCP connection was made, whatever the server then answered.
bool Reaches(string exe, string url)
{
    var info = new ProcessStartInfo(exe) { RedirectStandardOutput = true, UseShellExecute = false };
    foreach (string a in new[] { "-s", "-k", "-o", "NUL", "--noproxy", "*", "--connect-timeout", "6", "-m", "10",
                                 "-w", "%{time_connect}", url }) info.ArgumentList.Add(a);
    using var p = Process.Start(info)!;
    string time = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return time.Trim().Trim('0', '.', ',').Length > 0;
}

try
{
    Check("off: game reaches the allowed address", Reaches(game, $"https://{Allowed}/"));
    Check("off: game reaches the other address", Reaches(game, $"https://{Other}/"));

    var blocked = new ConcurrentBag<string>();
    bool lost = false;
    var ranges = new[] { IpRange.ParseCidr("127.0.0.0/8"), IpRange.ParseCidr($"{Allowed}/32") };
    using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
    listener.Start();
    using (await StrictFirewall.StartAsync([game], ranges, blocked.Add, () => lost = true, Path.GetFullPath(args[0])))
    {
        Check("on: game reaches the allowed address", Reaches(game, $"https://{Allowed}/"));
        Check("on: game cannot reach the other address", !Reaches(game, $"https://{Other}/"));
        Reaches(game, $"tftp://{Other}/x"); // a UDP send; judged by the report below
        Check("on: game reaches loopback", Reaches(game, $"http://127.0.0.1:{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}/"));
        Check("on: another program is not affected", Reaches(bystander, $"https://{Other}/"));
        await Task.Delay(1500);
        foreach (string entry in blocked.Distinct()) Tee($"STRICT BLOCKED {entry}");
        Check("on: the blocked TCP connection was reported", blocked.Any(b => b.StartsWith($"tcp {Other}:443")));
        Check("on: the blocked UDP packet was reported", blocked.Any(b => b.StartsWith($"udp {Other}:69")));
        Check("on: helper still running", !lost);
    }
    Check("off again: game reaches the other address", Reaches(game, $"https://{Other}/"));
}
catch (OperationCanceledException) { Check("administrator prompt accepted", false); }
catch (Exception ex) { Check($"firewall started ({ex.Message})", false); }
finally { Directory.Delete(dir, true); }

Tee(failures == 0 ? "ALL PASSED" : $"{failures} FAILED");
return failures;
