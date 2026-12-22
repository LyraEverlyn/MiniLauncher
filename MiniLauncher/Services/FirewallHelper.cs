using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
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

    /// <summary>The launcher's side: turns the strict firewall on and off.</summary>
    public sealed class StrictFirewall : IDisposable
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly Process _helper;
        private volatile bool _stopping;

        private StrictFirewall(NamedPipeServerStream pipe, Process helper)
        {
            _pipe = pipe;
            _helper = helper;
        }

        /// <summary>
        /// Starts the helper and returns once Windows confirms the filters are active. Throws
        /// <see cref="OperationCanceledException"/> when the user declines the UAC prompt.
        /// </summary>
        /// <param name="onLost">Called if the helper ends without being asked, which means the filters are gone.</param>
        public static async Task<StrictFirewall> StartAsync(IEnumerable<string> executables, IEnumerable<IpRange> allowed,
            Action<string> onBlocked, Action onLost, string? helperPath = null)
        {
            string name = $"MiniLauncher-{Guid.NewGuid():N}";
            var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            Process? helper = null;
            try
            {
                try
                {
                    helper = await Task.Run(() => Process.Start(new ProcessStartInfo
                    {
                        FileName = helperPath ?? Environment.ProcessPath!,
                        Arguments = $"{FirewallHelper.Argument} {name} {Environment.ProcessId}",
                        UseShellExecute = true,
                        Verb = "runas",
                        WindowStyle = ProcessWindowStyle.Hidden,
                    })) ?? throw new InvalidOperationException("The firewall helper did not start.");
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
                {
                    throw new OperationCanceledException("The administrator prompt was declined.", ex);
                }

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
                // Only the process just elevated may answer, not something in the game that found the pipe.
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out uint client) || client != helper.Id)
                    throw new InvalidOperationException("An unexpected program answered as the firewall helper.");

                var writer = new StreamWriter(pipe) { AutoFlush = true };
                foreach (string path in executables) await writer.WriteLineAsync($"APP {path}").ConfigureAwait(false);
                foreach (var range in allowed) await writer.WriteLineAsync($"NET {range}").ConfigureAwait(false);
                await writer.WriteLineAsync("GO").ConfigureAwait(false);

                var reader = new StreamReader(pipe);
                string? reply = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                if (reply != "ON") throw new InvalidOperationException(reply ?? "The firewall helper stopped unexpectedly.");

                var firewall = new StrictFirewall(pipe, helper);
                _ = firewall.ReadAsync(reader, onBlocked, onLost);
                return firewall;
            }
            catch (Exception ex)
            {
                pipe.Dispose(); // the helper exits when the pipe closes
                helper?.Dispose();
                if (ex is OperationCanceledException && ex.InnerException is not Win32Exception)
                    throw new TimeoutException("The firewall helper did not respond.", ex);
                throw;
            }
        }

        private async Task ReadAsync(StreamReader reader, Action<string> onBlocked, Action onLost)
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    if (line.StartsWith("BLOCKED ")) onBlocked(line[8..]);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
            if (!_stopping) onLost();
        }

        /// <summary>Turns the firewall off and waits briefly for Windows to have removed the filters.</summary>
        public void Dispose()
        {
            _stopping = true;
            _pipe.Dispose();
            try { _helper.WaitForExit(3000); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            _helper.Dispose();
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint processId);
    }
}
