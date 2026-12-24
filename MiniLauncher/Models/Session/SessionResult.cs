namespace MiniLauncher.Models
{
    /// <summary>What the protections did during one play session.</summary>
    /// <param name="KillReason">Why the game was force-closed, or null.</param>
    /// <param name="BlockedPrograms">Paths of the programs the game tried to start, one entry per attempt.</param>
    /// <param name="UnexpectedHosts">Blocked hosts the game has no known reason to contact. Routine blocks (telemetry,
    /// invites) are only in the log, so an ordinary session ends without a message.</param>
    /// <param name="DevBridgeContact">Why the dev-bridge connection was cut, or null.</param>
    /// <param name="SweptFiles">Files quarantined before the game started.</param>
    public sealed record SessionResult(string? KillReason, IReadOnlyList<string> BlockedPrograms,
        IReadOnlyCollection<string> UnexpectedHosts, string? DevBridgeContact, IReadOnlyList<string> SweptFiles)
    {
        /// <summary>True when there is something to tell the player.</summary>
        public bool HasFindings => KillReason != null || BlockedPrograms.Count > 0 || UnexpectedHosts.Count > 0
            || DevBridgeContact != null || SweptFiles.Count > 0;

        /// <summary>The findings as text for the player.</summary>
        public string Describe()
        {
            var parts = new List<string>();
            if (SweptFiles.Count > 0)
                parts.Add($"Removed {SweptFiles.Count} suspicious file(s) from the game's data\\www cache " +
                    "before launch (quarantined for review):\n" +
                    string.Join("\n", SweptFiles.Take(10).Select(p => "  " + p)) +
                    (SweptFiles.Count > 10 ? $"\n  …(+{SweptFiles.Count - 10} more)" : ""));
            if (KillReason != null)
                parts.Add($"The game was force-closed because {KillReason}.");
            if (DevBridgeContact != null)
                parts.Add($"Cut the game's connection to the dev-bridge hub: {DevBridgeContact}");
            if (BlockedPrograms.Count > 0)
                parts.Add("Programs the game tried to start (blocked):\n" + string.Join("\n",
                    BlockedPrograms.GroupBy(p => p, StringComparer.OrdinalIgnoreCase)
                                   .Select(g => $"  {g.Key} (x{g.Count()})")));
            if (UnexpectedHosts.Count > 0)
                parts.Add("Network hosts the game tried to reach (blocked):\n" +
                    string.Join("\n", UnexpectedHosts.Select(h => $"  {h}")));
            return string.Join("\n\n", parts);
        }
    }
}
