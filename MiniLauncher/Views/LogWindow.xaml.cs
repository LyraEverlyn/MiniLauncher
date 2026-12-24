using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MiniLauncher.Services;

namespace MiniLauncher.Views
{
    /// <summary>
    /// A live view of the log, one page per subject. It opens on the alerts, so an ordinary session shows nothing to
    /// worry about. Opened from the launcher's or the tray's "Nhật ký"; it never opens by itself.
    /// </summary>
    public partial class LogWindow : Window
    {
        private readonly LogFiles _files;
        private readonly ObservableCollection<LogEntry> _shown = [];
        private readonly DispatcherTimer _timer;
        private IReadOnlyList<LogEntry> _entries = [];
        private string? _fingerprint;
        private LogPage _page = LogPage.Alerts;

        public LogWindow(LogFiles files)
        {
            _files = files;
            InitializeComponent();
            // Show the real running build in the title bar (the installed-apps list can't tell you the build).
            Title = $"MiniLauncher v{AppInfo.Version} — Nhật ký";
            Lines.ItemsSource = _shown;
            Lines.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (_, _) => CopySelected()));

            Refresh();
            // Not in the XAML: there it would already run for the first tab, while the window is still being built.
            foreach (var tab in new[] { AlertsTab, NetworkTab, ProtectionTab, AllTab }) tab.Checked += Tab_Checked;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            _timer.Tick += (_, _) => Refresh();
            _timer.Start();
            Closed += (_, _) => _timer.Stop();
            Loaded += (_, _) => ScrollToEnd();
        }

        private void Refresh()
        {
            string fingerprint = _files.Fingerprint();
            if (fingerprint == _fingerprint) return;
            _fingerprint = fingerprint;
            _entries = _files.Read();
            ShowPage(keepPlace: true);
        }

        private void Tab_Checked(object sender, RoutedEventArgs e)
        {
            _page = Enum.Parse<LogPage>((string)((RadioButton)sender).Tag);
            ShowPage(keepPlace: false);
        }

        private void ShowPage(bool keepPlace)
        {
            var lines = LogFilter.Page(_entries, _page);
            // Follow new lines only while the newest one is in view, so reading older ones is not interrupted.
            bool follow = !keepPlace || IsAtEnd();
            if (keepPlace && LogFilter.Added(_shown, lines) is { } added)
                foreach (var line in added) _shown.Add(line);
            else
            {
                _shown.Clear();
                foreach (var line in lines) _shown.Add(line);
            }

            int alerts = LogFilter.LatestAlerts(_entries);
            AlertsTab.Content = $"Cảnh báo  {alerts}";

            bool empty = lines.All(l => l.IsSession);
            Lines.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            EmptyPanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            EmptyTitle.Text = _page == LogPage.Alerts ? "Không có cảnh báo nào" : "Chưa có dòng nào";
            EmptyTitle.Foreground = _page == LogPage.Alerts ? (Brush)FindResource("SafeBrush") : Brushes.White;
            EmptyDetail.Text = _page == LogPage.Alerts ? "Launcher chưa ghi nhận dấu hiệu tấn công." : "Các dòng sẽ hiện ở đây khi bạn vào game.";

            StatusText.Text = _page switch
            {
                LogPage.Alerts => (alerts == 0 ? "Phiên này không có cảnh báo" : $"Phiên này có {alerts} cảnh báo") +
                    $". File: {_files.PathOf(LogKind.Attack)}",
                LogPage.Network => $"File: {_files.PathOf(LogKind.Network)}",
                LogPage.Protection => $"File: {_files.PathOf(LogKind.Protection)}",
                _ => $"Thư mục: {_files.Folder}",
            };
            if (follow) ScrollToEnd();
        }

        private void ScrollToEnd()
        {
            if (_shown.Count > 0) Lines.ScrollIntoView(_shown[^1]);
        }

        private bool IsAtEnd() => FindScroller(Lines) is not { } s || s.VerticalOffset >= s.ScrollableHeight - 4;

        private static ScrollViewer? FindScroller(DependencyObject node)
        {
            if (node is ScrollViewer scroller) return scroller;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (FindScroller(VisualTreeHelper.GetChild(node, i)) is { } found) return found;
            return null;
        }

        private void CopySelected()
        {
            var selected = Lines.SelectedItems.Cast<LogEntry>().ToHashSet();
            if (selected.Count == 0) return;
            string text = string.Join(Environment.NewLine,
                _shown.Where(selected.Contains).Select(l => $"{l.Time:yyyy-MM-dd HH:mm:ss.fff} {l.Text}"));
            try { Clipboard.SetText(text); }
            catch (System.Runtime.InteropServices.ExternalException) { /* another program holds the clipboard */ }
        }

        private void OpenFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(_files.Folder);
                Process.Start(new ProcessStartInfo { FileName = _files.Folder, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Không mở được thư mục log:\n{ex.Message}", "MiniLauncher",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void Emergency_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(
                    "Chạy CHẾ ĐỘ KHẨN CẤP?\n\n" +
                    "Sẽ: lưu dấu vết → cắt mạng game → đóng game → cách ly file lạ → tóm tắt.\n" +
                    "Dùng khi bạn lỡ bấm nhầm thứ gì đó hoặc thấy bất thường.",
                    "MiniLauncher", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            {
                EmergencyController.Fire("người dùng bấm Khẩn cấp (cửa sổ Nhật ký)", manual: true);
            }
        }
    }
}
