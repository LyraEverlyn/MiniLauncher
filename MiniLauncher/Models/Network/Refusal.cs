namespace MiniLauncher.Models
{
    /// <summary>Why a connection was refused. Only <see cref="PayloadHost"/> is a sign of an attack.</summary>
    public enum RefusalKind { Telemetry, InviteChannel, PayloadHost, NotOfficial }

    /// <summary>A rule's decision to refuse a connection.</summary>
    /// <param name="Target">What was refused, as listed in the summary after play.</param>
    /// <param name="LogLine">Written to the log the first time this target is refused.</param>
    public sealed record Refusal(RefusalKind Kind, string Target, string LogLine);
}
