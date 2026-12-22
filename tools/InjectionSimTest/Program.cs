// Simulates what a Lua-injection payload would try to do on the machine and checks how each launcher
// protection layer responds. BENIGN: this never injects anything and never runs a real attack. It only
// acts out the three EFFECTS an injected payload would attempt — start another program, drop an executable
// into the game folder, and reach an unknown host — using harmless stand-ins (cmd/ping/curl copies and a
// dummy file), and reports what each layer did.
//
//   InjectionSimTest <path to MiniLauncher.exe>
//
// One administrator prompt appears, for the network layer only (the strict firewall needs admin). The real
// game is never touched, so there is no risk to the game account.
using System.Collections.Concurrent;
using System.Diagnostics;
using MiniLauncher.Services;

if (args.Length < 1)
{
    Console.Error.WriteLine("Usage: InjectionSimTest <path to MiniLauncher.exe>");
    return 2;
}
string launcher = Path.GetFullPath(args[0]);
int failures = 0;
void Check(string what, bool ok)
{
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}");
    if (!ok) failures++;
}
void Log(string m) => Console.WriteLine($"        [{DateTime.Now:HH:mm:ss.fff}] {m}");

Console.WriteLine("Acting out an injected payload's three moves against the launcher's defenses.");
Console.WriteLine("(Nothing is injected; harmless stand-ins are used.)\n");

// 1) The payload tries to start another program (e.g. open cmd) -> GameGuard.
Console.WriteLine("1) Payload tries to launch another program  ->  process guard");
{
    string dir = Directory.CreateTempSubdirectory("inj-proc").FullName;
    try
    {
        string game = Path.Combine(dir, "game.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), game);
        string ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
        // The stand-in "game" (a cmd copy) tries to spawn ping.exe, standing in for the payload opening cmd.
        using var guard = GameGuard.Start(game, $"/c \"\"{ping}\" -n 2 127.0.0.1\"", strict: false, Log,
            extraAllowed: new[] { game });
        var blocked = await guard.Completion;
        Check("the program the payload tried to start was blocked",
            blocked.Any(p => p.EndsWith("ping.exe", StringComparison.OrdinalIgnoreCase)));
    }
    finally { try { Directory.Delete(dir, true); } catch { } }
}

// 2) The payload drops an executable into the game folder -> FileDropWatchdog.
Console.WriteLine("\n2) Payload drops an executable into the game folder  ->  file watchdog");
{
    string dir = Directory.CreateTempSubdirectory("inj-drop").FullName;
    try
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watchdog = new FileDropWatchdog(dir, r => tcs.TrySetResult(r));
        await Task.Delay(300); // let the watcher arm
        File.WriteAllText(Path.Combine(dir, "payload.exe"), "MZ"); // harmless stand-in, just needs the .exe name
        var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(8)));
        Check("the dropped executable was caught", done == tcs.Task);
    }
    finally { try { Directory.Delete(dir, true); } catch { } }
}

// 3) The payload reaches out to an unknown host -> strict firewall (needs admin).
Console.WriteLine("\n3) Payload reaches an unknown host  ->  strict firewall (admin prompt)");
{
    string dir = Directory.CreateTempSubdirectory("inj-net").FullName;
    const string allowed = "1.1.1.1", other = "9.9.9.9";
    try
    {
        string game = Path.Combine(dir, "game.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "curl.exe"), game);
        bool Reaches(string url)
        {
            var info = new ProcessStartInfo(game) { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (string a in new[] { "-s", "-k", "-o", "NUL", "--noproxy", "*",
                                         "--connect-timeout", "6", "-m", "10", "-w", "%{time_connect}", url })
                info.ArgumentList.Add(a);
            using var p = Process.Start(info)!;
            string t = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return t.Trim().Trim('0', '.', ',').Length > 0;
        }

        var blocked = new ConcurrentBag<string>();
        var ranges = new[] { IpRange.ParseCidr("127.0.0.0/8"), IpRange.ParseCidr($"{allowed}/32") };
        try
        {
            using var firewall = await StrictFirewall.StartAsync(new[] { game }, ranges, blocked.Add, () => { }, launcher);
            Check("the game still reaches an allowed (official-server stand-in) address", Reaches($"https://{allowed}/"));
            Check("the game is blocked from reaching an unknown host", !Reaches($"https://{other}/"));
            await Task.Delay(1000);
            foreach (string entry in blocked.Distinct()) Console.WriteLine($"        firewall reported: {entry}");
        }
        catch (OperationCanceledException)
        {
            Check("administrator prompt accepted (needed for the firewall layer)", false);
        }
    }
    finally { try { Directory.Delete(dir, true); } catch { } }
}

Console.WriteLine();
Console.WriteLine(failures == 0
    ? "ALL LAYERS RESPONDED — an injected payload trying these three moves would be stopped at each."
    : $"{failures} CHECK(S) FAILED — see above.");
Console.WriteLine("Note: this tests the EFFECTS of a payload. Purely in-memory actions (reading info and sending it");
Console.WriteLine("out through the game's own official server) are not covered by any external layer.");
return failures;
