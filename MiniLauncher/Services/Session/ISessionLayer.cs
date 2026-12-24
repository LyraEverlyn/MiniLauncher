namespace MiniLauncher.Services
{
    /// <summary>
    /// One part of a play session: a protection, or the game itself. <see cref="GameSession"/> starts the layers in
    /// order and disposes them in reverse. Dispose must also work when Start failed half way or never ran.
    /// </summary>
    public interface ISessionLayer : IDisposable
    {
        Task StartAsync(SessionContext context);
    }
}
