namespace MiniLauncher.Services
{
    /// <summary>Refuses the hosts attackers download payloads from. Reaching for one is a sign of an attack.</summary>
    public sealed class PayloadHostRule(HostFilter filter) : IConnectionRule
    {
        public Refusal? Check(ConnectionRequest request) =>
            filter.IsAllowed(request.Host) ? null
                : new(RefusalKind.PayloadHost, request.Host, $"NET BLOCKED {request.Text}");
    }
}
