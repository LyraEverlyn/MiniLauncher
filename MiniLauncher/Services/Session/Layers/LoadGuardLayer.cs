using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Puts <see cref="LoadGuard"/> and <see cref="RoomGuard"/> into the game as soon as it has loaded its Lua library,
    /// then reports what they refuse. Off unless the player turned them on: they are the only protections that touch the
    /// game's memory. One layer, because both hang on the same call in the game.
    /// </summary>
    /// <param name="open">Opens a process's memory; the test injects a fake.</param>
    /// <param name="hashOf">Hashes the library's file; the test injects a fake.</param>
    /// <param name="allowGameFix">Whether the game's own fix may run; the test injects a fake.</param>
    /// <param name="roomFilters">Which room filters are on right now; the test injects a fake.</param>
    /// <param name="kickAfter">How many refused commands in ten seconds get a player kicked; the test injects a fake.</param>
    /// <param name="codeGuard">Whether <see cref="LoadGuard"/> goes in; null asks the saved setting when the session starts.</param>
    public sealed class LoadGuardLayer(Func<uint, IGameMemory>? open = null, Func<string, string>? hashOf = null,
        string? evidenceFolder = null, Func<bool>? allowGameFix = null,
        Func<RoomFilters>? roomFilters = null, bool? codeGuard = null, Func<int>? kickAfter = null) : ISessionLayer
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
        private readonly Func<RoomFilters> _roomFilters = roomFilters ?? (() => LockdownSettings.RoomFilters);
        private readonly Func<int> _kickAfter = kickAfter ?? (() => LockdownSettings.RoomKickAfter);
        private bool _codeGuard = codeGuard ?? true;
        private readonly CancellationTokenSource _stop = new();
        private readonly Dictionary<uint, Watched> _processes = [];
        private SessionContext? _context;
        private bool _installedOnce;
        private int _refused;

        private sealed class Watched(IGameMemory memory)
        {
            public IGameMemory Memory => memory;
            public LoadGuard? Guard;
            public RoomGuard? Room;
            public SenderCheck? Senders;
            public bool NoSenders;
            public readonly HashSet<string> RoomReady = [];
            public bool GaveUp;
            public int Checked, GameFixes;
        }

        public Task StartAsync(SessionContext context)
        {
            _codeGuard = codeGuard ?? LockdownSettings.LoadGuardOn;
            if (!_codeGuard && _roomFilters() == RoomFilters.None) return Task.CompletedTask;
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
                    IReadOnlyCollection<uint> running;
                    // The session closes the job when the game exits, a while before it takes this layer down.
                    try { running = gameProcesses(); }
                    catch (ObjectDisposedException) { return; }
                    Step(context, running);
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
                if (process.Guard == null && process.Room == null) TryInstall(context, pid, process);
                else Check(context, pid, process);
            }
        }

        private void TryInstall(SessionContext context, uint pid, Watched process)
        {
            if (process.Memory.FindModule(LoadGuard.Module) is not { } module) return;
            try
            {
                string hash = _hashOf(module.Path);
                RoomFilters filters = _roomFilters();
                RoomGuard? room = filters == RoomFilters.None ? null
                    : RoomGuard.Place(process.Memory, module.Base, hash, filters, _kickAfter());
                if (_codeGuard)
                {
                    process.Guard = LoadGuard.Install(process.Memory, module.Base, hash, _allowGameFix(), room?.Entry);
                    context.Log.Info($"Code guard is in place (pid {pid}): text from other players can no longer run as code");
                }
                else if (room == null) { process.GaveUp = true; return; } // the last filter was turned off meanwhile
                else room.Redirect(module.Base);
                process.Room = room;
                _installedOnce = true;
                if (room != null) context.Log.Info($"Room guard is waiting for the game to start (pid {pid}): {filters}");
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
                if (process.Guard is { } guard) CheckCode(context, pid, process, guard);
                if (process.Room is { } room)
                {
                    RoomFilters filters = _roomFilters();
                    CheckSenders(context, pid, process, room, filters.HasFlag(RoomFilters.AutoKick));
                    room.SetFilters(filters, _kickAfter());
                    foreach (var line in room.TakeEvents()) Report(context, pid, process, line);
                }
                if (process.Guard?.IsInPlace() ?? process.Room!.IsInPlace()) return;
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

        // Only while the auto-kick is on. Without it the script cannot tell who sent a command, and so kicks nobody.
        private void CheckSenders(SessionContext context, uint pid, Watched process, RoomGuard room, bool on)
        {
            if (process.NoSenders) return;
            try
            {
                if (process.Senders is { } check)
                {
                    if (!check.IsInPlace()) throw new InvalidOperationException("the game undid the change");
                    check.Set(on);
                }
                else if (on && process.Memory.FindModule(SenderCheck.Module) is { } module)
                {
                    process.Senders = SenderCheck.Install(process.Memory, module.Base, _hashOf(module.Path), room.Senders);
                    context.Log.Info($"Auto-kick can tell who really sends a command (pid {pid})");
                }
            }
            catch (Exception ex)
            {
                process.NoSenders = true;
                context.Log.Warn($"Auto-kick is not working, the sender of a command cannot be checked: {ex.Message}");
                context.View.Warn("Tự kick không hoạt động vì không kiểm tra được người gửi. Lệnh phá phòng vẫn bị chặn. Xem Nhật ký.");
            }
        }

        private void CheckCode(SessionContext context, uint pid, Watched process, LoadGuard guard)
        {
            // Being in place does not prove that the game goes through the guard; a count above zero does.
            int before = process.Checked;
            process.Checked = guard.Checked;
            if (before == 0 && process.Checked > 0)
                context.Log.Info($"Code guard is working (pid {pid}): it has started checking what the game reads");
            int fixes = guard.GameFixes;
            if (process.GameFixes == 0 && fixes > 0)
                context.Log.Info($"Code guard let the game's own fix in start_announcement.lua run (pid {pid}): exactly the approved copy");
            process.GameFixes = fixes;
            foreach (var refused in guard.TakeRefused()) Report(context, refused);
        }

        private static void Report(SessionContext context, uint pid, Watched process, RoomEvent line)
        {
            string from = line.Detail is "" or "?" ? "sender unknown" : $"from Mini ID {line.Detail}";
            string times = line.Count > 1 ? $", {line.Count} times so far" : "";
            switch (line.Kind)
            {
                case "command": context.Log.Attack($"ROOM COMMAND REFUSED: {line.Name}, {from}{times}"); break;
                case "kick": context.Log.Attack($"FORGED KICK REFUSED: {line.Name}, {from}{times}"); break;
                case "spam": context.Log.Warn($"Room guard dropped a notice: {line.Name}, {from}{times}"); break;
                case "item": context.Log.Info($"Room guard let a shop item through: {line.Name}, for Mini ID {line.Detail}{times}"); break;
                case "autokick": context.Log.Attack($"AUTO-KICK: {line.Name}, Mini ID {line.Detail}"); break;
                case "trace": context.Log.Warn($"Room guard trace: {line.Name} (sender {line.Detail})"); break;
                case "ready":
                    // Again and again when the game replaces its own functions; once is enough in the log.
                    if (process.RoomReady.Add(line.Name))
                        context.Log.Info($"Room guard is watching the game's {line.Name} (pid {pid})");
                    break;
                case "removed":
                    process.RoomReady.Remove(line.Name);
                    context.Log.Info($"Room guard gave the game its own {line.Name} back (pid {pid})");
                    break;
                default: context.Log.Warn($"Room guard problem with the game's {line.Name}: {line.Detail}"); break;
            }
        }

        // The count is from the last look, up to half a second before the process ended.
        private static void LogTotal(SessionContext context, uint pid, Watched process)
        {
            if (process.Room != null && process.RoomReady.Count == 0)
                context.Log.Info($"Room guard had no filter in place when pid {pid} ended");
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

        private void Fail(SessionContext context, string reason)
        {
            if (_codeGuard)
            {
                context.Log.Warn($"Code guard is NOT protecting the game: {reason}");
                context.View.Warn("Chưa chặn được mã trong lời mời, game đang chạy KHÔNG có lớp này. Xem Nhật ký.");
            }
            if (_roomFilters() == RoomFilters.None) return;
            context.Log.Warn($"Room guard is NOT protecting the game: {reason}");
            context.View.Warn("Chưa chặn được phá phòng, văng game và spam, game đang chạy KHÔNG có lớp này. Xem Nhật ký.");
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
