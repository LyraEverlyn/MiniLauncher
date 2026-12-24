namespace MiniLauncher.Services
{
    /// <summary>
    /// What to do about an attack after it was stopped. The player's "Kill on attack" switch picks which one a
    /// session uses.
    /// </summary>
    public interface IAttackResponse
    {
        /// <summary>A watchdog stopped a clear attack sign, such as a dropped program.</summary>
        void OnAttackSign(string reason);

        /// <summary>The proxy refused a payload host. The download is already blocked either way.</summary>
        void OnPayloadHost(string host);
    }

    /// <summary>Kill on attack: closes the game.</summary>
    /// <param name="emergency">The full emergency response, which closes the game and saves evidence.</param>
    /// <param name="killGame">Closes the game at once.</param>
    public sealed class CloseGameResponse(Action<string> emergency, Action<string> killGame) : IAttackResponse
    {
        public void OnAttackSign(string reason) => emergency(reason);
        public void OnPayloadHost(string host) => killGame($"game tried to reach a blocked host: {host}");
    }

    /// <summary>
    /// Rescue mode: warns and leaves the game open, so a targeted account can log in to change its password or
    /// remove a hostile friend while the payload still cannot download.
    /// </summary>
    public sealed class RescueModeResponse(Action<string> warn, LogSink log) : IAttackResponse
    {
        public void OnAttackSign(string reason)
        {
            log.Attack($"ATTACK SIGN (rescue mode, game left OPEN): {reason}");
            warn(reason);
        }

        public void OnPayloadHost(string host) =>
            log.Attack($"Blocked host {host} — download refused; game left OPEN ('Kill on attack' is off, rescue mode)");
    }
}
