using System.Windows;
using MiniLauncher.Services;

namespace MiniLauncher.Views
{
    // The saved device ID on the protection page. Nothing changes until the player presses a button and says Yes.
    public partial class MainWindow
    {
        private const string DeviceIdTitle = "MiniLauncher — Device ID";

        private readonly DeviceIdChanger _deviceId = DeviceIdChanger.ForGame(Log);

        private void RefreshDeviceId_Click(object sender, RoutedEventArgs e) => ChangeDeviceId(_deviceId.Refresh,
            "Đổi sang một Device ID ngẫu nhiên mới?\n\n" +
            "Mã đang dùng được lưu lại, bấm \"Mã trước\" để quay về.");

        private void RestoreDeviceId_Click(object sender, RoutedEventArgs e) => ChangeDeviceId(_deviceId.Restore,
            "Quay về Device ID trước lần đổi gần nhất?");

        private void ResetDeviceId_Click(object sender, RoutedEventArgs e) => ChangeDeviceId(_deviceId.ResetToHardware,
            "Về Device ID gốc theo phần cứng?\n\n" +
            "Mã đang lưu sẽ được xóa, launcher gốc của game tự tạo lại mã gốc ở lần mở tới. " +
            "Nếu mã gốc đang bị ban thì máy sẽ bị ban lại.\n\n" +
            "Mã đang dùng được lưu lại, bấm \"Mã trước\" để quay về.");

        private void ChangeDeviceId(Action change, string question)
        {
            if (GameInstall.RunningProcessNames().Count > 0)
            {
                _prompts.Show("Game đang chạy. Hãy thoát game (cả launcher gốc) rồi đổi Device ID.", DeviceIdTitle, PromptIcon.Warning);
                return;
            }
            if (!_prompts.Ask(question, DeviceIdTitle, PromptIcon.Information, defaultYes: false)) return;
            try { change(); }
            catch (Exception ex)
            {
                Log.Warn($"Device ID not changed: {ex.Message}");
                _prompts.Show($"Không đổi được Device ID, mã cũ vẫn giữ nguyên.\n\n{ex.Message}", DeviceIdTitle, PromptIcon.Error);
            }
            ShowDeviceId();
        }

        private void ShowDeviceId()
        {
            try
            {
                DeviceIdText.Text = _deviceId.Current is { } id
                    ? DeviceIdFormat.Short(id) : "Chưa có, launcher gốc sẽ tự tạo";
                RestoreDeviceIdButton.IsEnabled = _deviceId.CanRestore;
            }
            catch (Exception ex)
            {
                Log.Warn($"Device ID could not be read: {ex.Message}");
                DeviceIdText.Text = "Không đọc được, xem Nhật ký";
                RestoreDeviceIdButton.IsEnabled = false;
            }
        }
    }
}
