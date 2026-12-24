namespace MiniLauncher.Models
{
    /// <summary>Why a connection was refused. Only <see cref="PayloadHost"/> is a sign of an attack.</summary>
    public enum RefusalKind { Telemetry, InviteChannel, PayloadHost, NotOfficial }

    /// <summary>A rule's decision to refuse a connection.</summary>
    /// <param name="Target">What was refused, as listed after play.</param>
    /// <param name="LogLine">Written to the log the first time this target is refused.</param>
    public sealed record Refusal(RefusalKind Kind, string Target, string LogLine)
    {
        /// <summary>
        /// False for telemetry and invites, which the game tries in every session and the player chose to refuse.
        /// True for a host the game has no known reason to contact.
        /// </summary>
        public bool IsUnexpected => Kind is RefusalKind.PayloadHost or RefusalKind.NotOfficial;
    }
}
