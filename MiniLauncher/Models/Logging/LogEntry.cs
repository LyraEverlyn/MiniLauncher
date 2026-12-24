namespace MiniLauncher.Models
{
    /// <summary>One line of the log.</summary>
    /// <param name="SessionVersion">For the line that marks the launcher being opened, its version; otherwise null.</param>
    public sealed record LogEntry(DateTime Time, LogKind Kind, string Text, string? SessionVersion = null)
    {
        /// <summary>True for the line that marks the launcher being opened.</summary>
        public bool IsSession => SessionVersion != null;

        public bool IsAlert => !IsSession && Kind is (LogKind.Warning or LogKind.Attack);
    }
}
