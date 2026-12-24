namespace MiniLauncher.Models
{
    /// <summary>What a log line is about. It decides the file the line goes to and how the log window shows it.</summary>
    public enum LogKind
    {
        /// <summary>The protections going on and off, and the game starting and ending.</summary>
        Protection,
        /// <summary>Connections, including the routine refusals (telemetry, invites).</summary>
        Network,
        /// <summary>Something the player should look at: a protection that failed, a file moved away.</summary>
        Warning,
        /// <summary>A sign of an attack, or what was done about one.</summary>
        Attack,
    }
}
