using MiniLauncher.Services;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MiniWorldLauncher
{
    public partial class MainWindow : Window
    {
        public MainWindow() { InitializeComponent(); this.Loaded += MainWindow_Loaded; }
        private async void MainWindow_Loaded(object sender, RoutedEventArgs e) => await AutoUpdaterService.CheckAndApplyUpdateAsync();


        private void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left) this.DragMove();
        }
        private void Minimize_Click(object sender, RoutedEventArgs e) => this.WindowState = WindowState.Minimized;
        private void Close_Click(object sender, RoutedEventArgs e) => this.Close();



        private async void LaunchButton_Click(object sender, RoutedEventArgs e)
        {
            string apiId = "410";
            if (ApiIdComboBox.SelectedItem is ComboBoxItem selectedItem)
                apiId = selectedItem.Content.ToString() ?? apiId;

            string deviceId = "WIN" + GenerateHex(16);
            string parentHwnd = "0";

            LaunchButton.IsEnabled = false;
            await LaunchGameAsync(deviceId, parentHwnd, apiId);
            LaunchButton.IsEnabled = true;
        }

        private static readonly string GuardLogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiniLauncher", "guard.log");

        private static void WriteGuardLog(string message)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(GuardLogPath)!);
                File.AppendAllText(GuardLogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private string GenerateHex(int bytesCount)
        {
            byte[] randomBytes = new byte[bytesCount];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(randomBytes);
            }
            return Convert.ToHexString(randomBytes).ToLower();
        }

        private async Task LaunchGameAsync(string deviceId, string parentHwnd, string apiId)
        {
            try
            {
                string appDataPath = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string exeDir = Path.Combine(appDataPath, "miniworldOverseasgame");
                string exePath = Path.Combine(exeDir, "MiniGameApp.exe");

                if (!File.Exists(exePath))
                {
                    MessageBox.Show("Cannot find miniworldOverseasgame on your computer. Please check your installation.",
                                    "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                string sessionId = GenerateHex(16);
                string rawString = $"account=MNWPC&deviceId={deviceId}&sessionId={sessionId}&userNames=&openstring=&apiid={apiId}";
                byte[] rawBytes = Encoding.UTF8.GetBytes(rawString);
                string encodedStr = Convert.ToBase64String(rawBytes);
                string finalBaseInfo = encodedStr.TrimEnd('=') + "*";
                string arguments = $"parenthwnd={parentHwnd}&baseinfo={finalBaseInfo}";

                bool strict = StrictGuardCheckBox.IsChecked == true;
                WriteGuardLog($"Game started, strict={strict}");
                using var guard = GameGuard.Start(exePath, arguments, strict, WriteGuardLog);

                // The launcher stays in the background to guard the game until it exits.
                this.Hide();
                var blocked = await guard.Completion;
                WriteGuardLog($"Game exited, {blocked.Count} blocked");

                if (blocked.Count > 0)
                {
                    var lines = blocked.GroupBy(path => path, StringComparer.OrdinalIgnoreCase)
                                       .Select(group => $"{group.Key} (x{group.Count()})");
                    MessageBox.Show($"The game tried to start these programs and they were blocked:\n\n{string.Join("\n", lines)}\n\nLog: {GuardLogPath}",
                                    "MiniLauncher", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                this.Show();
                MessageBox.Show($"An error occurred while launching the game:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}