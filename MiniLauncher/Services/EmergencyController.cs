namespace MiniLauncher.Services
{
    /// <summary>
    /// One place every emergency trigger goes through — the global hotkey, the tray item, the log-window button,
    /// and the watchdogs when they see a clear attack. The launcher sets <see cref="Handler"/> while a game
    /// session is active (and clears it when the game exits); callers just invoke <see cref="Fire"/> and do not
    /// need to know how the response is wired. A short busy window coalesces a burst of triggers (several
    /// watchdogs firing at once) into a single run.
    /// </summary>
    public static class EmergencyController
    {
        private static readonly object _gate = new();
        private static bool _busy;

        /// <summary>Set by the launcher while a game session is active; null otherwise.</summary>
        public static Action<string>? Handler { get; set; }

        /// <summary>True only while a game session is active (an emergency can actually do something).</summary>
        public static bool IsArmed => Handler != null;

        /// <summary>
        /// Requests an emergency run with the given reason. Ignored if no session is active, or if one is already
        /// running (so repeated or simultaneous triggers do not stack).
        /// </summary>
        public static void Fire(string reason)
        {
            Action<string>? handler;
            lock (_gate)
            {
                if (_busy) return;
                handler = Handler;
                if (handler == null) return;
                _busy = true;
            }
            try { handler(reason); }
            finally { lock (_gate) { _busy = false; } }
        }
    }
}
