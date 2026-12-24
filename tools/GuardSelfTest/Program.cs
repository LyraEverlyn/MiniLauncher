using System.Diagnostics;
using MiniLauncher.Services;

namespace MiniLauncher.GuardSelfTest;

// Launches a chosen program under the same GameGuard the launcher uses, treating that program as the
// game, and prints every process the guard blocks. Point it at attack_sim.py (see README) to check on a
// real machine that the guard stops the game from starting cmd, PowerShell or other programs.
//
//   GuardSelfTest [--strict] <program> [args...]
//
// It never runs anything itself; it only runs the program you name. Use the benign attack_sim.py, not a
// real attack.
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        bool strict = false;
        var rest = new List<string>(args);
        if (rest.Count > 0 && rest[0] == "--strict")
        {
            strict = true;
            rest.RemoveAt(0);
        }

        if (rest.Count == 0)
        {
            Console.Error.WriteLine("Usage: GuardSelfTest [--strict] <program> [args...]");
            Console.Error.WriteLine(@"Example: GuardSelfTest C:\Windows\py.exe attack_sim.py");
            return 2;
        }

        string program = Path.GetFullPath(rest[0]);
        if (!File.Exists(program))
        {
            Console.Error.WriteLine($"Not found: {program}");
            return 2;
        }

        string arguments = string.Join(" ", rest.Skip(1).Select(Quote));
        Console.WriteLine($"Running under guard (strict={strict}): {program} {arguments}");
        Console.WriteLine("The program below plays the part of the game. Watch for BLOCKED lines.\n");

        // Treat the program we launch as the game, so the guard protects it and blocks only its children.
        using var guard = GameGuard.Start(program, arguments, strict, (_, message) => Log(message), extraAllowed: new[] { program });
        var blocked = await guard.Completion;

        Console.WriteLine();
        if (blocked.Count == 0)
        {
            Console.WriteLine("Nothing was blocked. If the program tried to start other apps, the guard did not stop them.");
        }
        else
        {
            Console.WriteLine($"Guard blocked {blocked.Count} program(s):");
            foreach (var group in blocked.GroupBy(p => p, StringComparer.OrdinalIgnoreCase))
                Console.WriteLine($"  {group.Key} (x{group.Count()})");
        }
        return 0;
    }

    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiniLauncher", "logs", "launcher.log");

    // Print to the console and mirror into the launcher's log, so the launcher's live log window
    // shows the guard's blocks in real time during this test.
    private static void Log(string message)
    {
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [SELFTEST] {message}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string Quote(string value) =>
        value.Contains(' ') && !value.StartsWith('"') ? $"\"{value}\"" : value;
}
