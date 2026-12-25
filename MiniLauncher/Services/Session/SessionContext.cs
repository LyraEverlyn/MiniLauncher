namespace MiniLauncher.Services
{
    /// <summary>What the layers of one play session share.</summary>
    public sealed class SessionContext
    {
        public SessionContext(string exePath, string arguments, LaunchOptions options, ISessionView view, LogSink log)
        {
            ExePath = exePath;
            Arguments = arguments;
            Options = options;
            View = view;
            Log = log;
            Response = options.KillSwitch
                ? new CloseGameResponse(reason => EmergencyController.Fire(reason), reason => Guard?.KillAll(reason))
                : new RescueModeResponse(reason => view.Warn(
                    $"Đã chặn một dấu hiệu tấn công, game vẫn mở (chế độ cứu acc): {reason}"), log);
        }

        public string ExePath { get; }
        public string ExeDir => System.IO.Path.GetDirectoryName(ExePath)!;
        public string Arguments { get; }
        public LaunchOptions Options { get; }
        public ISessionView View { get; }
        public LogSink Log { get; }
        public IAttackResponse Response { get; }
        public DateTime StartedUtc { get; } = DateTime.UtcNow;

        // Filled in by the layers as they start.

        /// <summary>The player-data folders that existed before the game started.</summary>
        public IReadOnlyList<string> DataDirs { get; set; } = [];
        public IReadOnlyList<string> SweptFiles { get; set; } = [];
        /// <summary>Null when the network filter is off.</summary>
        public GameProxy? Proxy { get; set; }
        /// <summary>The user's other folders are closed to a game started with a <see cref="FencedToken"/>.</summary>
        public bool ReadFence { get; set; }
        public GameGuard? Guard { get; set; }
        public SessionWatchdogs? Watchdogs { get; set; }
    }
}
