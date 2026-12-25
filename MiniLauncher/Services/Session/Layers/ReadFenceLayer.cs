using System.Diagnostics;
using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Has the game started with a <see cref="FencedToken"/>, which cannot read the user's files, after opening the Mini
    /// World folders to it and hiding what is on other drives. Then checks it by trying to read as the game would: only
    /// what Windows really refused is reported as closed. If the game could not read its own folders either, it starts
    /// without the fence.
    /// </summary>
    public sealed class ReadFenceLayer(Func<SessionContext, PrivateFolders>? folders = null) : ISessionLayer
    {
        private readonly Func<SessionContext, PrivateFolders> _folders =
            folders ?? (context => PrivateFolders.OfThisPc([context.ExeDir, .. context.DataDirs]));
        private readonly List<string> _changed = [];
        private readonly CancellationTokenSource _stop = new();
        private LogSink? _log;

        public async Task StartAsync(SessionContext context)
        {
            if (!LockdownSettings.ReadFenceOn) return;
            _log = context.Log;
            context.View.ShowLaunchStatus("Khóa file ngoài Mini World, lần đầu mất vài phút");
            string? problem;
            try { problem = await Task.Run(() => Raise(context)); }
            catch (Exception ex)
            {
                context.Log.Warn($"read fence: could NOT be set up, the game starts without it: {ex.Message}");
                problem = "Chưa chặn được game đọc file ngoài Mini World. Xem Nhật ký.";
            }
            context.View.ShowLaunchStatus(null);
            if (!context.ReadFence) Lift();
            if (problem != null) context.View.Warn(problem);
        }

        private string? Raise(SessionContext context)
        {
            var log = context.Log;
            var watch = Stopwatch.StartNew();
            var folders = _folders(context);
            using var token = FencedToken.Create(GameLayer.LowIntegrity, log);

            var own = folders.Readable();
            var earlier = new List<string>();
            foreach (string folder in own)
            {
                var one = Stopwatch.StartNew();
                if (GameReadFence.Allow(folder))
                    log.Info($"read fence: {folder} opened to the game for the first time, in {one.Elapsed.TotalSeconds:0.0} s");
                else earlier.Add(folder);
            }
            if (own.FirstOrDefault(f => !GameReadFence.CanRead(token, f)) is { } lost)
            {
                log.Warn($"read fence: not used, because the game could not read its own folder {lost}");
                return "Chưa chặn được game đọc file ngoài Mini World, vì game sẽ không đọc được thư mục của chính nó. Xem Nhật ký.";
            }
            var personal = folders.Personal();
            var elsewhere = folders.Elsewhere();
            // Personal folders get no entry: the token already keeps the game out, and Windows Defender's Controlled folder
            // access shows the player a warning for every program that changes Documents or Pictures.
            foreach (string path in elsewhere) Change(path, GameReadFence.Hide);
            foreach (string folder in folders.Landmarks()) Change(folder, GameReadFence.ShowExistence);

            int open = 0, visible = 0;
            foreach (string path in personal)
                if (GameReadFence.FindLeak(token, path) is { } leak)
                {
                    open++;
                    log.Warn($"read fence: {path} is NOT closed to the game: {leak}");
                }
            foreach (string path in elsewhere)
                if (!GameReadFence.IsHidden(token, path))
                {
                    visible++;
                    log.Warn($"read fence: {path} is NOT hidden from the game");
                }

            context.ReadFence = true;
            // Tens of thousands of files take half a minute to look at, so the game does not wait for it.
            _ = Task.Run(() => FindMovedIn(earlier, log));
            log.Info($"read fence (tested in {watch.Elapsed.TotalSeconds:0.0} s): {personal.Count - open} of {personal.Count} personal files " +
                $"and folders closed, {elsewhere.Count - visible} of {elsewhere.Count} on other drives hidden; readable: {string.Join(", ", own)}");
            return open + visible == 0 ? null : $"Còn {open + visible} mục ngoài Mini World mà game vẫn đọc được. Xem Nhật ký.";
        }

        private void FindMovedIn(List<string> folders, LogSink log)
        {
            try
            {
                foreach (string folder in folders)
                    if (GameReadFence.AllowMovedIn(folder, _stop.Token) is > 0 and var changed)
                        log.Info($"read fence: {changed} items moved into {folder} are now readable to the game");
            }
            catch (OperationCanceledException) { /* the game has exited; the next launch looks again */ }
            catch (Exception ex) { log.Info($"read fence: the search for moved files stopped: {ex.Message}"); }
        }

        private void Change(string path, Action<string> change)
        {
            try
            {
                change(path);
                if (!_changed.Contains(path)) _changed.Add(path);
            }
            catch (Exception ex) { _log!.Info($"read fence: no entry on {path}: {ex.Message}"); } // the test decides
        }

        // The entries on the game's own folders stay, so that the next launch has little to do.
        private void Lift()
        {
            foreach (string path in _changed)
            {
                // A left-over entry harms nothing: no other program has the game's mark.
                try { if (Path.Exists(path)) GameReadFence.Reset(path); }
                catch (Exception ex) { _log?.Info($"read fence: entry left on {path}: {ex.Message}"); }
            }
            _changed.Clear();
        }

        public void Dispose()
        {
            _stop.Cancel();
            Lift();
        }
    }
}
