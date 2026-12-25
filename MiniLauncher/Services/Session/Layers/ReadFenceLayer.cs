namespace MiniLauncher.Services
{
    /// <summary>
    /// Closes everything outside the Mini World folders to the game, then checks it by trying to read as the game would.
    /// Only what Windows really refused is reported as closed. If the game could not read its own folders either, the
    /// fence is taken away and the game starts without it.
    /// </summary>
    public sealed class ReadFenceLayer(Func<SessionContext, PrivateFolders>? folders = null) : ISessionLayer
    {
        private readonly Func<SessionContext, PrivateFolders> _folders =
            folders ?? (context => PrivateFolders.OfThisPc([context.ExeDir, .. context.DataDirs]));
        private readonly List<string> _closed = [];
        private LogSink? _log;

        public async Task StartAsync(SessionContext context)
        {
            if (!LockdownSettings.ReadFenceOn) return;
            _log = context.Log;
            string? problem;
            try { problem = await Task.Run(() => Close(context)); }
            catch (Exception ex)
            {
                context.Log.Warn($"read fence: could NOT be set up, the game starts without it: {ex.Message}");
                Lift();
                problem = "Chưa chặn được game đọc file ngoài Mini World. Xem Nhật ký.";
            }
            if (problem != null) context.View.Warn(problem);
        }

        private string? Close(SessionContext context)
        {
            var log = context.Log;
            var folders = _folders(context);
            using var token = FencedToken.Create(GameLayer.LowIntegrity, log);
            var targets = folders.Find();
            int refused = 0;
            foreach (string path in targets)
            {
                string? leak;
                try
                {
                    GameReadFence.Close(path);
                    lock (_closed) _closed.Add(path);
                    leak = GameReadFence.FindLeak(token, path);
                }
                catch (Exception ex) { leak = ex.Message; }
                if (leak == null) refused++;
                else log.Warn($"read fence: {path} is NOT closed to the game: {leak}");
            }

            var lost = folders.Readable().Where(f => !GameReadFence.CanRead(token, f)).ToList();
            if (lost.Count > 0)
            {
                log.Warn($"read fence: removed, because the game could not read its own folder {lost[0]}");
                Lift();
                return "Chưa chặn được game đọc file ngoài Mini World, vì game sẽ không đọc được thư mục của chính nó. Xem Nhật ký.";
            }

            context.ReadFence = true;
            log.Info($"read fence: Windows refused the game {refused} of {targets.Count} files and folders outside Mini World " +
                $"(tested); still readable: {string.Join(", ", folders.Readable())}");
            return refused == targets.Count ? null
                : $"Còn {targets.Count - refused} mục ngoài Mini World mà game vẫn đọc được. Xem Nhật ký.";
        }

        /// <summary>Opens everything again.</summary>
        private void Lift()
        {
            lock (_closed)
            {
                foreach (string path in _closed)
                {
                    // A left-over entry harms nothing: no other program has the game's mark.
                    try { if (System.IO.Path.Exists(path)) GameReadFence.Open(path); }
                    catch (Exception ex) { _log?.Info($"read fence: entry left on {path}: {ex.Message}"); }
                }
                _closed.Clear();
            }
        }

        public void Dispose() => Lift();
    }
}
