using System.Windows;
using MiniLauncher.Services;

namespace MiniLauncher.Views
{
    // The window itself. The protection page is in MainWindow.Protection.cs and
    // MainWindow.DeviceId.cs, a play session in MainWindow.Session.cs.
    public partial class MainWindow : Window
    {
        private readonly IUserPrompts _prompts = new MessageBoxPrompts();
        private readonly EmergencyHotkeys _hotkeys = new();
        private LogWindow? _logWindow;

        public MainWindow()
        {
            InitializeComponent();
            VersionLabel.Text = $"v{AppInfo.Version}";
            LoadProtection();
            ShowDeviceId();
            this.Loaded += MainWindow_Loaded;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _hotkeys.Attach(this);
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // Snapshot any game ALREADY running BEFORE the awaits below. The warning must fire only for a game
            // that was up when the launcher opened (= started outside the launcher). A game the player starts
            // DURING the update / file-check awaits is this launcher's own and must not be flagged — doing the
            // check only after the awaits false-warned on device (race between the slow file check and launch).
            List<string> preExisting;
            try { preExisting = GameInstall.RunningProcessNames(); }
            catch { preExisting = []; }

            await new AutoUpdaterService(_prompts).CheckAndApplyUpdateAsync();
            await new GameFileCheck(_prompts, Log).RunAsync();
            WarnIfGameRunningUnprotected(preExisting);
        }

        // If the game was already running when the launcher opened, it was started OUTSIDE the launcher and so
        // has none of its protection (no guard, no firewall, no watchdogs). Warn so the player can close it and
        // re-launch through the launcher. Only the pre-existing snapshot counts (see MainWindow_Loaded).
        private void WarnIfGameRunningUnprotected(List<string> running)
        {
            try
            {
                if (running.Count == 0) return;
                Log.Warn($"WARNING: game already running outside the launcher ({string.Join(", ", running)}) — unprotected");
                MessageBox.Show(
                    "Mini World đang chạy NGOÀI launcher nên KHÔNG được bảo vệ (không có guard, firewall hay watchdog).\n\n" +
                    "Để được bảo vệ: hãy thoát game, rồi mở lại bằng nút trong launcher này.\n\n" +
                    $"Tiến trình đang chạy: {string.Join(", ", running)}",
                    "Game đang chạy không được bảo vệ", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch { /* best-effort warning only */ }
        }

        private void Minimize_Click(object sender, RoutedEventArgs e) => this.WindowState = WindowState.Minimized;
        private void Close_Click(object sender, RoutedEventArgs e) => this.Close();
        private void OpenLog_Click(object sender, RoutedEventArgs e) => ShowLogWindow();

        // Opens the live log, or brings it to the front if it is already open.
        private void ShowLogWindow()
        {
            if (_logWindow != null)
            {
                if (_logWindow.WindowState == WindowState.Minimized)
                    _logWindow.WindowState = WindowState.Normal;
                _logWindow.Activate();
                return;
            }

            // Ownerless, so it stays visible on its own while the launcher window hides during play.
            _logWindow = new LogWindow(Diagnostics.Files);
            _logWindow.Closed += (_, _) => _logWindow = null;
            _logWindow.Show();
        }

        private static LogSink Log => Diagnostics.Log;
    }
}
