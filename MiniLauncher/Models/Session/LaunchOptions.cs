namespace MiniLauncher.Models
{
    /// <summary>What the player chose for one launch of the game.</summary>
    /// <param name="Strict">Windows refuses the game every child process.</param>
    /// <param name="NetFilter">The game's traffic goes through the filtering proxy.</param>
    /// <param name="KillSwitch">An attack sign closes the game; off is the account-rescue mode, which only warns.</param>
    /// <param name="BlockTelemetry">Refuse the game's device-info reports.</param>
    public sealed record LaunchOptions(bool Strict, bool NetFilter, bool KillSwitch, bool BlockTelemetry);
}
