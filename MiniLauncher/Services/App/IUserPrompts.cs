namespace MiniLauncher.Services
{
    public enum PromptIcon { Information, Warning, Error }

    /// <summary>Questions and messages for the player, so services can ask without depending on a window.</summary>
    public interface IUserPrompts
    {
        void Show(string text, string title, PromptIcon icon);

        /// <summary>A Yes/No question; true for Yes. <paramref name="defaultYes"/> is the preselected button.</summary>
        bool Ask(string text, string title, PromptIcon icon, bool defaultYes);
    }
}
