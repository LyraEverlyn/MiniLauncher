using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace MiniWorldLauncher
{
    /// <summary>
    /// A live view of the guard log. It tails the log file on disk so it shows every line the launcher
    /// writes while the game runs (blocked programs, kill reasons, blocked hosts) in real time, and keeps
    /// working no matter which part of the launcher wrote the line. Open it from the launcher's "Nhật ký"
    /// button, or it opens by itself when a game is launched.
    /// </summary>
    public partial class LogWindow : Window
    {
        public static readonly string LogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiniLauncher", "guard.log");

        private const int MaxShownChars = 400_000; // keep the view from growing without bound

        private readonly DispatcherTimer _timer;
        private long _offset;
        private bool _follow = true; // keep pinned to the newest line unless the user scrolls up

        public LogWindow()
        {
            InitializeComponent();
            // Show the real running build in the title bar (the installed-apps list can't tell you the build).
            this.Title = $"MiniLauncher v{MiniLauncher.Services.AppInfo.Version} — Nhật ký bảo vệ";

            // Show the tail that already exists, then follow new lines from the end of the file.
            LoadExistingTail();

            // Track whether the view is at the bottom, so new lines only pull it down while it already is.
            LogBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnLogScrolled));

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            _timer.Tick += (_, _) => Pump();
            _timer.Start();

            // The text box is not laid out yet in the constructor, so pin to the end once the window renders.
            Loaded += (_, _) => { LogBox.ScrollToEnd(); _follow = true; };

            Closed += (_, _) => _timer.Stop();
            UpdateStatus();
        }

        private void OnLogScrolled(object sender, ScrollChangedEventArgs e)
        {
            if (e.ExtentHeightChange != 0)
            {
                // The content grew (a new line was appended). Don't treat that as the user scrolling away;
                // if we were pinned to the bottom, stay pinned.
                if (_follow) LogBox.ScrollToEnd();
                return;
            }

            // A real scroll (user or viewport): follow only while at/near the bottom.
            _follow = e.ViewportHeight <= 0
                      || e.VerticalOffset >= e.ExtentHeight - e.ViewportHeight - 4;
        }

        private void LoadExistingTail()
        {
            try
            {
                if (!File.Exists(LogPath))
                {
                    LogBox.Text = "(Chưa có dòng nào — khiên chưa chặn gì, hoặc chưa mở game qua launcher.)\r\n";
                    _offset = 0;
                    return;
                }

                using var fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                string all = reader.ReadToEnd();
                _offset = fs.Length;

                // Only keep the last chunk so opening a long log stays snappy.
                var lines = all.Replace("\r\n", "\n").Split('\n');
                if (lines.Length > 400)
                    all = string.Join("\r\n", lines.Skip(lines.Length - 400));
                else
                    all = string.Join("\r\n", lines);

                LogBox.Text = all;
                LogBox.ScrollToEnd();
            }
            catch (Exception ex)
            {
                LogBox.Text = $"(Không đọc được file log: {ex.Message})\r\n";
                _offset = 0;
            }
        }

        private void Pump()
        {
            try
            {
                if (!File.Exists(LogPath)) return;

                using var fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length < _offset) _offset = 0; // the file was rotated or cleared
                if (fs.Length == _offset) return;

                fs.Seek(_offset, SeekOrigin.Begin);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                string fresh = reader.ReadToEnd();
                _offset = fs.Length;

                if (fresh.Length == 0) return;

                Append(fresh.Replace("\r\n", "\n").Replace("\n", "\r\n"));
            }
            catch (IOException) { /* writer had the file; try again next tick */ }
            catch (UnauthorizedAccessException) { }
        }

        private void Append(string text)
        {
            LogBox.AppendText(text);

            if (LogBox.Text.Length > MaxShownChars)
                LogBox.Text = LogBox.Text.Substring(LogBox.Text.Length - MaxShownChars);

            if (_follow) LogBox.ScrollToEnd(); // follow new lines while the user is at the bottom
            UpdateStatus();
        }

        private void UpdateStatus() => StatusText.Text = $"File: {LogPath}";

        private void Clear_Click(object sender, RoutedEventArgs e)
        {
            // Clears only what is shown; the file on disk is left untouched.
            LogBox.Clear();
        }

        private void OpenFile_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                if (!File.Exists(LogPath)) File.WriteAllText(LogPath, "");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = LogPath,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Không mở được file log:\n{ex.Message}", "MiniLauncher",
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
                MiniLauncher.Services.EmergencyController.Fire("người dùng bấm Khẩn cấp (cửa sổ Nhật ký)", manual: true);
            }
        }

        private void TopMost_Checked(object sender, RoutedEventArgs e) => Topmost = true;
        private void TopMost_Unchecked(object sender, RoutedEventArgs e) => Topmost = false;
    }
}
