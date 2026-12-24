using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace MiniLauncher.Services
{
    /// <summary>
    /// The elevated half of the strict firewall. The launcher starts a second copy of itself as administrator
    /// (one UAC prompt); that copy installs the filters and holds them until the launcher closes the pipe, dies,
    /// or asks it to stop. The launcher and the game stay unelevated.
    /// </summary>
    public static class FirewallHelper
    {
        public const string Argument = "--firewall-helper";

        /// <summary>Entry point of the elevated process: <c>--firewall-helper pipeName launcherPid</c>.</summary>
        public static int Run(string pipeName, int launcherPid)
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(10000);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out uint server) || server != launcherPid)
                return 2;

            using var reader = new StreamReader(pipe);
            using var writer = new StreamWriter(pipe) { AutoFlush = true };

            var executables = new List<string>();
            var ranges = new List<IpRange>();
            while (true)
            {
                string? line = reader.ReadLine();
                if (line == null) return 3;
                if (line == "GO") break;
                if (line.StartsWith("APP ")) executables.Add(line[4..]);
                else if (line.StartsWith("NET ")) ranges.Add(IpRange.ParseCidr(line[4..]));
            }

            // Windows reports refused connections on its own thread, so hand them to this queue instead of
            // writing to the pipe there. It is bounded: a flood drops reports, never memory.
            using var blocked = new BlockingCollection<string>(1000);
            GameFirewall firewall;
            try { firewall = new GameFirewall(executables, ranges, entry => blocked.TryAdd(entry)); }
            catch (Exception ex)
            {
                writer.WriteLine($"ERROR {ex.Message.ReplaceLineEndings(" ")}");
                return 1;
            }

            using (firewall)
            {
                writer.WriteLine("ON");
                new Thread(() =>
                {
                    try { foreach (string entry in blocked.GetConsumingEnumerable()) writer.WriteLine($"BLOCKED {entry}"); }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
                }) { IsBackground = true }.Start();

                // Returns when the launcher closes its end or its process ends.
                try { while (reader.ReadLine() != null) { } }
                catch (IOException) { }
            }
            return 0;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint processId);
    }
}
