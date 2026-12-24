namespace MiniLauncher.Models
{
    /// <summary>What a persistence watch found.</summary>
    public sealed record PersistenceHit(string Target, string Reason, bool ForceClose, bool IsFile);
}
