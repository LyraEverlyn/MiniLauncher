namespace MiniLauncher.Services
{
    /// <summary>
    /// Refuses the game's own telemetry / device-info hosts, whatever the other rules allow. It is NOT an attack, so
    /// the game keeps running. Can be turned off during play if the game ever misbehaves without it.
    /// </summary>
    public sealed class TelemetryRule : IConnectionRule
    {
        public volatile bool Enabled = true;

        public Refusal? Check(ConnectionRequest request) =>
            Enabled && HostFilter.IsTelemetry(request.Host)
                ? new(RefusalKind.Telemetry, request.Host,
                    $"TELEMETRY BLOCKED {request.Host} (device-info report; game not closed)")
                : null;
    }
}
