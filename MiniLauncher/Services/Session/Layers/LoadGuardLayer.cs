using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Puts <see cref="LoadGuard"/> into the game as soon as it has loaded its Lua library, then reports what the guard
    /// refuses. Off unless the player turned it on: it is the only protection that touches the game's memory.
    /// </summary>
    /// <param name="open">Opens a process's memory; the test injects a fake.</param>
    /// <param name="hashOf">Hashes the library's file; the test injects a fake.</param>
    /// <param name="allowGameFix">Whether the game's own fix may run; the test injects a fake.</param>
    public sealed class LoadGuardLayer(Func<uint, IGameMemory>? open = null, Func<string, string>? hashOf = null,
        string? evidenceFolder = null, Func<bool>? allowGameFix = null) : ISessionLayer
    {
        private static readonly TimeSpan SearchInterval = TimeSpan.FromMilliseconds(20);
        private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(500);
        // The game loads the library within its first seconds, long before login.
        private static readonly TimeSpan SearchLimit = TimeSpan.FromMinutes(2);

        private const int MaxSaved = 200;

        private readonly Func<uint, IGameMemory> _open = open ?? (pid => new GameMemory(pid));
        private readonly Func<string, string> _hashOf = hashOf ?? LoadGuard.HashOf;
        private readonly string _evidence = evidenceFolder ?? AppPaths.InData("evidence");
        private readonly Func<bool> _allowGameFix = allowGameFix ?? (() => LockdownSettings.GameFixOn);
        private readonly CancellationTokenSource _stop = new();
        private readonly Dictionary<uint, Watched> _processes = [];
        private SessionContext? _context;
        private bool _installedOnce;
        private int _refused;

        private sealed class Watched(IGameMemory memory)
        {
            public IGameMemory Memory => memory;
            public LoadGuard? Guard;
            public bool GaveUp;
            public int Checked, GameFixes;
        }

        public Task StartAsync(SessionContext context)
        {
            if (!LockdownSettings.LoadGuardOn) return Task.CompletedTask;
            if (context.Guard is not { } guard) return Task.CompletedTask;
            _ = RunAsync(context, guard.ProcessIds, _stop.Token);
            return Task.CompletedTask;
        }

        /// <summary>Runs until cancelled. Call on the UI thread: it warns through the view.</summary>
        public async Task RunAsync(SessionContext context, Func<IReadOnlyCollection<uint>> gameProcesses, CancellationToken stop)
        {
            var started = DateTime.UtcNow;
            bool warned = false;
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    Step(context, gameProcesses());
                    if (!_installedOnce && !warned && DateTime.UtcNow - started > SearchLimit)
                    {
                        warned = true;
                        Fail(context, $"{LoadGuard.Module} was never loaded");
                    }
                    bool searching = !_installedOnce && !warned;
                    await Task.Delay(searching ? SearchInterval : ReportInterval, stop);
                }
            }
            catch (OperationCanceledException) { /* the session ended */ }
            catch (Exception ex) when (!stop.IsCancellationRequested) { Fail(context, ex.Message); }
            catch { /* the game is going down with the session */ }
        }

        /// <summary>One look at every game process: installs the guard where it can, and collects refusals.</summary>
        public void Step(SessionContext context, IReadOnlyCollection<uint> running)
        {
            _context = context;
            foreach (uint gone in _processes.Keys.Except(running).ToList())
            {
                LogTotal(context, gone, _processes[gone]);
                _processes[gone].Memory.Dispose();
                _processes.Remove(gone);
            }
            foreach (uint pid in running)
            {
                if (!_processes.TryGetValue(pid, out var process))
                {
                    try { process = new Watched(_open(pid)); }
                    catch { continue; } // already exited
                    _processes[pid] = process;
                }
                if (process.GaveUp) continue;
                if (process.Guard == null) TryInstall(context, pid, process);
                else Check(context, pid, process);
            }
        }

        private void TryInstall(SessionContext context, uint pid, Watched process)
        {
            if (process.Memory.FindModule(LoadGuard.Module) is not { } module) return;
            try
            {
                process.Guard = LoadGuard.Install(process.Memory, module.Base, _hashOf(module.Path), _allowGameFix());
                _installedOnce = true;
                context.Log.Info($"Code guard is in place (pid {pid}): text from other players can no longer run as code");
            }
            catch (Exception ex)
            {
                process.GaveUp = true;
                Fail(context, ex.Message);
            }
        }

        private void Check(SessionContext context, uint pid, Watched process)
        {
            try
            {
                // Being in place does not prove that the game goes through the guard; a count above zero does.
                int before = process.Checked;
                process.Checked = process.Guard!.Checked;
                if (before == 0 && process.Checked > 0)
                    context.Log.Info($"Code guard is working (pid {pid}): it has started checking what the game reads");
                int fixes = process.Guard.GameFixes;
                if (process.GameFixes == 0 && fixes > 0)
                    context.Log.Info($"Code guard let the game's own fix in start_announcement.lua run (pid {pid}): exactly the approved copy");
                process.GameFixes = fixes;
                foreach (var refused in process.Guard.TakeRefused()) Report(context, refused);
                if (process.Guard.IsInPlace()) return;
                process.GaveUp = true;
                Fail(context, "the game undid the change");
            }
            catch (Exception ex)
            {
                // Reading fails once the process is exiting, which the next step sees as a missing process.
                process.GaveUp = true;
                context.Log.Info($"Code guard stopped reading pid {pid}: {ex.Message}");
            }
        }

        // The count is from the last look, up to half a second before the process ended.
        private static void LogTotal(SessionContext context, uint pid, Watched process)
        {
            if (process.Guard == null) return;
            if (process.Checked == 0)
                context.Log.Warn($"Code guard was in place (pid {pid}) but the game never sent it anything to check");
            else
                context.Log.Info($"Code guard checked {process.Checked} texts (pid {pid})");
        }

        private void Report(SessionContext context, RefusedCode refused)
        {
            if (refused.ServerReply is { } reply)
            {
                context.Log.Warn($"The server answered \"{reply}\" where the game expected data; the code guard did not run it");
                return;
            }
            _refused++;
            string file = Path.Combine(_evidence, $"refused_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{_refused}.txt");
            if (_refused > MaxSaved) file = "(not saved: too many)"; // a flood must not fill the disk
            else try
            {
                Directory.CreateDirectory(_evidence);
                File.WriteAllBytes(file, refused.Bytes);
            }
            catch (Exception ex) { file = $"(not saved: {ex.Message})"; }

            string start = refused.Text.ReplaceLineEndings(" ");
            if (start.Length > 160) start = start[..160];
            if (refused.LooksLikeOfficialFixes)
                context.Log.Warn($"Code guard refused what looks like the game's own version2.lua ({refused.Length} bytes), saved to {file}");
            else
            {
                string note = refused.LooksLikeGameFix ? " (looks like the game's start_announcement.lua, but is not the approved copy)" : "";
                context.Log.Attack($"CODE REFUSED ({refused.Length} bytes){note}, saved to {file}: {start}");
            }
        }

        private static void Fail(SessionContext context, string reason)
        {
            context.Log.Warn($"Code guard is NOT protecting the game: {reason}");
            context.View.Warn("Chưa chặn được mã trong lời mời, game đang chạy KHÔNG có lớp này. Xem Nhật ký.");
        }

        public void Dispose()
        {
            _stop.Cancel();
            foreach (var (pid, process) in _processes)
            {
                LogTotal(_context!, pid, process);
                process.Memory.Dispose();
            }
            _processes.Clear();
        }
    }
}
