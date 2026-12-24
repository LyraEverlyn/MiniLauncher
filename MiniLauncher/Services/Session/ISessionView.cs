namespace MiniLauncher.Services
{
    /// <summary>What a play session shows the player. Implemented by the launcher window.</summary>
    public interface ISessionView
    {
        /// <summary>Shows what a slow launch step is doing; null clears it.</summary>
        void ShowLaunchStatus(string? status);

        /// <summary>The game is running with every protection in place.</summary>
        void OnGameStarted();

        /// <summary>The game has exited; the protections are taken down after this returns.</summary>
        void OnGameExited(SessionResult result);

        /// <summary>A warning during play. Can be called from any thread.</summary>
        void Warn(string text);

        /// <summary>Shows the result of an emergency run and waits for the player. Can be called from any thread.</summary>
        void PresentEmergency(EmergencyReport report, bool manual);
    }
}
