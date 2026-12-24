using System.IO;
using System.Net;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Watches for the game connecting to Mini World's developer/studio hub and cuts that connection,
    /// without closing the game.
    /// </summary>
    /// <remarks>
    /// The game's "dev-to-game" bridge (the <c>__dev_to_game_*</c> globals in scriptsupport.lua) exposes
    /// <c>client.dohttp</c>/<c>dostring</c>/<c>dofile</c> — fetch-a-URL-and-run, run-a-string, read-a-file-and-run
    /// — to whatever drives the bridge. The bridge is a WebSocket the game dials OUT to a fixed hub
    /// (<c>ws://120.24.63.165:4000</c>, with a dev HTTP port 4103), and it only runs when the client is in
    /// developer mode. A normal retail client never connects there.
    ///
    /// On contact the watchdog logs a warning and aborts that one TCP connection (best effort: needs the
    /// launcher to be elevated), leaving the rest of the game running. It keeps watching and cuts the link
    /// again if it reconnects. It does not force-close the game — that response is reserved for clearer attack
    /// signs (a dropped executable, a shell, a logon-persistence change). It works in any network-filter mode
    /// (a raw WebSocket to a bare IP bypasses the HTTP proxy) and only acts on connections owned by a game
    /// executable, so a separate studio/editor process the player runs themselves is left alone.
    /// </remarks>
    public sealed class DevBridgeWatchdog : IDisposable
    {
        /// <summary>Fixed addresses of Mini World's dev/studio hub (from the decompiled config.lua).</summary>
        public static readonly string[] DefaultHubIps = ["120.24.63.165"];

        private const int PollIntervalMs = 300;

        /// <summary>A current TCP connection: the remote address, the owning process, and how to abort it.</summary>
        public readonly record struct Conn(IPAddress Remote, uint Pid, Action? Sever);

        private readonly IPAddress[] _hubIps;
        private readonly LogSink _log;
        private readonly Action<string>? _onContact;
        private readonly Func<uint, string?> _resolvePid;
        private readonly Func<IEnumerable<Conn>> _connections;
        private readonly CancellationTokenSource _cts = new();
        private int _warned;

        /// <summary>Set the first time a game process is seen reaching the hub; names what was cut.</summary>
        public string? ContactReason { get; private set; }

        /// <param name="onContact">
        /// Called once, with a human reason, the first time a game process connects to the hub. Wire this to a
        /// log/warning — NOT to a force-close.
        /// </param>
        /// <param name="hubIps">Hub addresses to watch; defaults to <see cref="DefaultHubIps"/>.</param>
        /// <param name="resolvePid">Maps an owning pid to its executable path; the test injects a fake.</param>
        /// <param name="connections">Source of current TCP connections; the test injects a fake.</param>
        public DevBridgeWatchdog(Action<string>? onContact = null, LogSink? log = null,
            IEnumerable<string>? hubIps = null, Func<uint, string?>? resolvePid = null,
            Func<IEnumerable<Conn>>? connections = null)
        {
            _onContact = onContact;
            _log = log ?? ((_, _) => { });
            _hubIps = (hubIps ?? DefaultHubIps).Select(IPAddress.Parse).ToArray();
            _resolvePid = resolvePid ?? ProcessImage.PathOf;
            _connections = connections ?? EnumerateTcpConnections;
            new Thread(Watch) { IsBackground = true, Name = "DevBridgeWatchdog" }.Start();
        }

        private void Watch()
        {
            // The whole loop is guarded: Dispose() cancels and disposes the token source from another
            // thread, and if that races with a read of the token here the WaitHandle is already gone. An
            // unhandled exception on this background thread would take the launcher down with it, so a
            // dispose-race must exit quietly instead.
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        foreach (Conn conn in _connections())
                        {
                            if (!IsHub(conn.Remote)) continue;
                            string? path = _resolvePid(conn.Pid);
                            if (!GameInstall.IsGameExecutable(path)) continue;
                            Handle(conn, path);
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Warn($"(dev-bridge watchdog poll failed: {ex.Message})");
                    }
                    _cts.Token.WaitHandle.WaitOne(PollIntervalMs);
                }
            }
            catch (ObjectDisposedException) { /* disposed during shutdown — stop quietly */ }
            catch (OperationCanceledException) { /* cancelled during shutdown — stop quietly */ }
            catch (Exception ex) { _log.Warn($"(dev-bridge watchdog stopped: {ex.Message})"); }
        }

        // Cut the link every time it appears; warn (and remember) only on the first contact, to avoid log spam.
        private void Handle(Conn conn, string? path)
        {
            string reason = $"game connected to the Mini World dev-bridge hub {conn.Remote} " +
                            $"(pid {conn.Pid}{(path != null ? ", " + Path.GetFileName(path) : "")}) — " +
                            "the remote-code (dohttp/dostring) channel; cutting the connection";
            if (Interlocked.Exchange(ref _warned, 1) == 0)
            {
                ContactReason = reason;
                _log.Attack($"WARNING: {reason}");
                _onContact?.Invoke(reason);
            }
            conn.Sever?.Invoke();
        }

        private bool IsHub(IPAddress remote) => Array.Exists(_hubIps, ip => ip.Equals(remote));

        private IEnumerable<Conn> EnumerateTcpConnections() =>
            from row in TcpTable.Read()
            // Established or still connecting — either way it is reaching the hub.
            where row.State is TcpTable.StateEstablished or TcpTable.StateSynSent
            select new Conn(TcpTable.Address(row.RemoteAddr), row.OwningPid, () => Sever(row));

        // Needs admin; if the launcher is not elevated this fails and the warning in the log is the only effect, so
        // the log line is the honest signal.
        private void Sever(TcpTable.Row row)
        {
            uint result = TcpTable.Abort(row);
            if (result == 0)
                _log.Warn("dev-bridge connection cut (SetTcpEntry ok)");
            else
                _log.Warn($"(could not cut dev-bridge connection, error {result}" +
                     (result == ERROR_ACCESS_DENIED ? " — run the launcher as administrator to cut it" : "") + ")");
        }

        public void Dispose()
        {
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { }
            _cts.Dispose();
        }

        private const uint ERROR_ACCESS_DENIED = 5;
    }
}
