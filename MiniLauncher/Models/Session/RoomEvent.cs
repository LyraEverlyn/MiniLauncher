namespace MiniLauncher.Models
{
    /// <summary>One line the filters in the game report.</summary>
    /// <param name="Kind">"command", "kick" or "spam" for something refused; "item" for one let through; "trace" for where a command came from; "ready", "removed" or "error" about a filter itself.</param>
    /// <param name="Name">What was refused, or which filter.</param>
    /// <param name="Detail">The Mini ID it came from, "?" when the game does not say, or the error.</param>
    /// <param name="Count">How often so far.</param>
    public sealed record RoomEvent(string Kind, string Name, string Detail, int Count);
}
