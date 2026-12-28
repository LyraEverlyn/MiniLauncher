namespace MiniLauncher.Models
{
    /// <summary>What <see cref="Services.RoomGuard"/> filters inside the game. The values are the ones roomguard.lua uses.</summary>
    [Flags]
    public enum RoomFilters
    {
        None = 0,
        /// <summary>Commands other players send to this player's room: teleports, bombs, changed rules.</summary>
        Commands = 1,
        /// <summary>Forged orders to leave the game: kicks and the black screen.</summary>
        Kicks = 2,
        /// <summary>Floods of notices and invitations.</summary>
        Spam = 4,
        /// <summary>
        /// Kicks a player out of this player's own room when their commands keep being refused. Needs <see cref="Commands"/>.
        /// </summary>
        AutoKick = 8,
    }
}
