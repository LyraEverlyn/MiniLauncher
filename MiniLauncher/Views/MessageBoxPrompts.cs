using System.Windows;
using MiniLauncher.Services;

namespace MiniLauncher.Views
{
    /// <summary>Asks the player with standard Windows message boxes.</summary>
    internal sealed class MessageBoxPrompts : IUserPrompts
    {
        public void Show(string text, string title, PromptIcon icon) =>
            MessageBox.Show(text, title, MessageBoxButton.OK, Image(icon));

        public bool Ask(string text, string title, PromptIcon icon, bool defaultYes) =>
            MessageBox.Show(text, title, MessageBoxButton.YesNo, Image(icon),
                defaultYes ? MessageBoxResult.Yes : MessageBoxResult.No) == MessageBoxResult.Yes;

        private static MessageBoxImage Image(PromptIcon icon) => icon switch
        {
            PromptIcon.Error => MessageBoxImage.Error,
            PromptIcon.Warning => MessageBoxImage.Warning,
            _ => MessageBoxImage.Information,
        };
    }
}
