using System.Diagnostics;
using System.IO;
using System.Windows;
using MiniLauncher.Services;

namespace MiniLauncher.Views
{
    // Starts a play session and shows what happens in it. What a session consists of is decided in GameSession.
    public partial class MainWindow : ISessionView
    {
        private TrayLayer? _tray;

        private async void LaunchButton_Click(object sender, RoutedEventArgs e)
        {
            string apiId = Api999.IsChecked == true ? "999" : "410";

            _launching = true;
            LaunchButton.IsEnabled = false;
            LaunchButton.Content = "Đang mở…";
            await LaunchGameAsync(apiId);
            _launching = false;
            LaunchButton.Content = "Vào game";
            LaunchButton.IsEnabled = true;
        }

        private async Task LaunchGameAsync(string apiId)
        {
            try
            {
                string exePath = Path.Combine(GameInstall.Dir, GameLaunch.Executable);
                if (!File.Exists(exePath))
                {
                    MessageBox.Show("Cannot find miniworldOverseasgame on your computer. Please check your installation.",
                                    "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                var options = new LaunchOptions(
                    Strict: StrictGuardCheckBox.IsChecked == true,
                    NetFilter: NetFilterCheckBox.IsChecked == true,
                    KillSwitch: KillSwitchCheckBox.IsChecked == true,
                    BlockTelemetry: TelemetryBlockCheckBox.IsChecked == true);
                // Record the real running build + settings at each launch, so guard.log always shows which
                // version is in use (the Windows installed-apps list is stuck at the installer's 1.1.0).
                WriteGuardLog($"=== MiniLauncher v{AppInfo.Version} launch — strict={options.Strict}, netFilter={options.NetFilter}, " +
                              $"killSwitch={options.KillSwitch}, telemetry={options.BlockTelemetry} ===");

                _tray = new TrayLayer();
                try
                {
                    await new GameSession(GameSession.StandardLayers(_tray)).RunAsync(
                        new SessionContext(exePath, GameLaunch.NewArguments(apiId), options, this, WriteGuardLog));
                }
                finally { _hotkeys.Reset(); }
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                ShowLaunchStatus(null);
                this.Show();
                MessageBox.Show($"An error occurred while launching the game:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>Show what a slow launch step is doing on the home page; null brings the summary back.</summary>
        public void ShowLaunchStatus(string? status)
        {
            _launchDetail = status;
            RefreshProtection();
        }

        void ISessionView.OnGameStarted()
        {
            // Show the live log so the player can watch what the guard blocks while playing. The launcher itself
            // stays in the background to guard the game until it exits.
            ShowLogWindow();
            this.Hide();
        }

        void ISessionView.OnGameExited(SessionResult result)
        {
            if (result.HasFindings)
                MessageBox.Show($"{result.Describe()}\n\nLog: {Diagnostics.GuardLogPath}",
                                "MiniLauncher", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        void ISessionView.Warn(string text) => Dispatcher.BeginInvoke(() => _tray?.Tray?.Warn(text));

        void ISessionView.PresentEmergency(EmergencyReport report, bool manual) =>
            Dispatcher.Invoke(() => PresentEmergency(report, manual));

        private static void PresentEmergency(EmergencyReport r, bool manual)
        {
            // 1. Possible-theft alert — the launcher cannot see a theft that happens inside the game, so this is
            //    worded as a possibility and points at the only sure fix: change the password from the phone. The
            //    opening line differs for a manual trigger (the player pressed it) vs an automatic one (a watchdog
            //    saw an attack), so a manual run does not falsely claim an attack was detected.
            string opening = manual
                ? $"Bạn đã bật chế độ khẩn cấp ({r.Reason})."
                : $"Launcher vừa phát hiện dấu hiệu nghiêm trọng:\n{r.Reason}";
            MessageBox.Show(
                "⚠️ CÓ THỂ TÀI KHOẢN BỊ CHIẾM\n\n" +
                opening + "\n\n" +
                "Nếu tài khoản bị chiếm, hãy làm NGAY từ ĐIỆN THOẠI:\n" +
                "  1. Mở Mini World trên điện thoại.\n" +
                "  2. ĐỔI MẬT KHẨU + bật 2FA.\n" +
                "  3. Đăng xuất tất cả thiết bị.\n\n" +
                "Launcher đã đóng game và lưu lại dấu vết, nhưng KHÔNG lấy lại được phiên đã bị trộm từ trước.",
                "MiniLauncher — nghi bị chiếm tài khoản", MessageBoxButton.OK, MessageBoxImage.Warning);

            // 2. Plain summary of what was found + where the evidence is.
            MessageBox.Show($"{r.Summary}", "MiniLauncher — chế độ khẩn cấp",
                MessageBoxButton.OK, MessageBoxImage.Information);

            // 3. Open the evidence folder so the player can look.
            try
            {
                if (r.EvidenceDir.Length > 0 && Directory.Exists(r.EvidenceDir))
                    Process.Start(new ProcessStartInfo { FileName = r.EvidenceDir, UseShellExecute = true });
            }
            catch { /* opening Explorer is best-effort */ }
        }
    }
}
