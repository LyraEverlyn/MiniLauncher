namespace MiniLauncher.Models
{
    /// <summary>The device ID as the game's official launcher keeps it, in two places. Null means absent.</summary>
    /// <param name="Registry">The registry value.</param>
    /// <param name="Profile">The achive_profile file, still encoded.</param>
    public sealed record DeviceIdState(string? Registry, string? Profile);
}
