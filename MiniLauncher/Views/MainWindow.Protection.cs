using MiniLauncher.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace MiniLauncher.Views
{
    // The two pages of the launcher window and the switches on the protection page. The switches only choose
    // what the next launch turns on; the protections themselves live in Services.
    public partial class MainWindow
    {
        private bool _launching;
        private string? _launchDetail; // what the launch is doing, shown in place of the protection summary

        private void LoadProtection()
        {
            OfficialOnlyCheckBox.IsChecked = LockdownSettings.OfficialOnlyOn;
            InviteBlockCheckBox.IsChecked = LockdownSettings.InviteBlockOn;
            FriendListCheckBox.IsChecked = LockdownSettings.FriendListOn;
            LoadGuardCheckBox.IsChecked = LockdownSettings.LoadGuardOn;
            var room = LockdownSettings.RoomFilters;
            RoomCommandsCheckBox.IsChecked = room.HasFlag(RoomFilters.Commands);
            RoomKicksCheckBox.IsChecked = room.HasFlag(RoomFilters.Kicks);
            RoomSpamCheckBox.IsChecked = room.HasFlag(RoomFilters.Spam);
            RoomAutoKickCheckBox.IsChecked = room.HasFlag(RoomFilters.AutoKick);
            ReadFenceCheckBox.IsChecked = LockdownSettings.ReadFenceOn;
            ReadBlockCheckBox.IsChecked = SensitiveFolderGuard.HasBlocks();
            RefreshProtection();
        }

        private void Protection_Click(object sender, RoutedEventArgs e)
        {
            // Same saved settings the tray menu writes, so a choice made in either place carries over.
            if (sender == OfficialOnlyCheckBox) LockdownSettings.OfficialOnlyOn = OfficialOnlyCheckBox.IsChecked == true;
            else if (sender == InviteBlockCheckBox) LockdownSettings.InviteBlockOn = InviteBlockCheckBox.IsChecked == true;
            else if (sender == FriendListCheckBox) LockdownSettings.FriendListOn = FriendListCheckBox.IsChecked == true;
            else if (sender == ReadFenceCheckBox) LockdownSettings.ReadFenceOn = ReadFenceCheckBox.IsChecked == true;
            else if (sender == LoadGuardCheckBox) LockdownSettings.LoadGuardOn = LoadGuardCheckBox.IsChecked == true;
            else if (sender == RoomCommandsCheckBox || sender == RoomKicksCheckBox || sender == RoomSpamCheckBox ||
                sender == RoomAutoKickCheckBox)
            {
                if (RoomCommandsCheckBox.IsChecked != true) RoomAutoKickCheckBox.IsChecked = false;
                LockdownSettings.RoomFilters = (RoomCommandsCheckBox.IsChecked == true ? RoomFilters.Commands : 0) |
                    (RoomKicksCheckBox.IsChecked == true ? RoomFilters.Kicks : 0) |
                    (RoomSpamCheckBox.IsChecked == true ? RoomFilters.Spam : 0) |
                    (RoomAutoKickCheckBox.IsChecked == true ? RoomFilters.AutoKick : 0);
            }
            RefreshProtection();
        }

        // Each click goes on to the next choice.
        private void RoomKickAfter_Click(object sender, RoutedEventArgs e)
        {
            int[] choices = LockdownSettings.RoomKickChoices;
            int now = Array.IndexOf(choices, LockdownSettings.RoomKickAfter);
            LockdownSettings.RoomKickAfter = choices[(now + 1) % choices.Length];
            RefreshProtection();
        }

        // Labels (or unlabels) the browser and Discord folders right away. The switch always ends on what is
        // really in place, never on what was asked for.
        private async void ReadBlock_Click(object sender, RoutedEventArgs e)
        {
            bool block = ReadBlockCheckBox.IsChecked == true;
            object description = ReadBlockCheckBox.Tag;
            ReadBlockCheckBox.IsEnabled = false;
            LaunchButton.IsEnabled = false; // the game must not start halfway through
            ReadBlockCheckBox.Tag = block ? "Đang chặn, chờ một chút…" : "Đang bỏ chặn, chờ một chút…";
            string? problem = null;
            try
            {
                if (block)
                {
                    int found = SensitiveFolderGuard.SensitiveFolders(includeDocuments: false).Count;
                    var done = await Task.Run(() => SensitiveFolderGuard.Block(includeDocuments: false, Log));
                    if (found == 0) problem = "Không tìm thấy thư mục trình duyệt hay Discord nào để chặn.";
                    else if (done.Count < found)
                        problem = $"Chỉ chặn được {done.Count}/{found} thư mục. Xem Nhật ký để biết thư mục nào chưa được bảo vệ.";
                }
                else
                {
                    await Task.Run(() => SensitiveFolderGuard.Restore(Log));
                    if (SensitiveFolderGuard.HasBlocks()) problem = "Một số thư mục chưa bỏ chặn được. Xem Nhật ký.";
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"read-block toggle failed: {ex.Message}");
                problem = "Không đổi được mục này. Xem Nhật ký.";
            }
            finally
            {
                ReadBlockCheckBox.IsChecked = SensitiveFolderGuard.HasBlocks();
                ReadBlockCheckBox.Tag = description;
                ReadBlockCheckBox.IsEnabled = true;
                LaunchButton.IsEnabled = !_launching;
                RefreshProtection();
            }
            if (problem != null)
                MessageBox.Show(problem, "MiniLauncher", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void RefreshProtection()
        {
            // These work inside the network filter, so without it they do nothing.
            bool filter = NetFilterCheckBox.IsChecked == true;
            OfficialOnlyCheckBox.IsEnabled = filter;
            TelemetryBlockCheckBox.IsEnabled = filter;
            InviteBlockCheckBox.IsEnabled = filter;
            FriendListCheckBox.IsEnabled = filter && InviteBlockCheckBox.IsChecked == true;
            RoomAutoKickCheckBox.IsEnabled = RoomCommandsCheckBox.IsChecked == true;
            RoomKickAfterButton.IsEnabled = RoomAutoKickCheckBox.IsEnabled && RoomAutoKickCheckBox.IsChecked == true;
            RoomKickAfterButton.Content = $"Ngưỡng: {LockdownSettings.RoomKickAfter} lệnh / 10 giây";

            CheckBox[] layers =
            [
                NetFilterCheckBox, OfficialOnlyCheckBox, TelemetryBlockCheckBox,
                StrictGuardCheckBox, KillSwitchCheckBox, ReadBlockCheckBox, ReadFenceCheckBox, InviteBlockCheckBox,
            ];
            var off = layers.Where(l => !(l.IsEnabled && l.IsChecked == true)).ToList();
            int on = layers.Length - off.Count;

            var state = (Brush)FindResource(off.Count == 0 ? "SafeBrush" : "WarnBrush");
            ShieldIcon.Stroke = state;
            ProtectionCount.Foreground = state;
            ProtectionCount.Text = off.Count == 0
                ? $"Đang bật đủ {on} lớp bảo vệ" : $"Đang bật {on}/{layers.Length} lớp bảo vệ";

            if (_launchDetail != null)
            {
                ProtectionTitle.Text = "Đang chuẩn bị vào game";
                ProtectionDetail.Text = _launchDetail;
                return;
            }
            ProtectionTitle.Text = off.Count == 0 ? $"Đủ {on} lớp bảo vệ" : $"{on}/{layers.Length} lớp bảo vệ";
            ProtectionDetail.Text =
                KillSwitchCheckBox.IsChecked != true ? "Chế độ cứu acc: game sẽ không tự đóng"
                : off.Count == 0 ? "Bấm để tùy chỉnh"
                : off.Count == 1 ? $"Đang tắt: {off[0].Content}"
                : $"Đang tắt {off.Count} lớp";
        }

        private void OpenProtection_Click(object sender, RoutedEventArgs e) => ShowPage(protection: true);
        private void Back_Click(object sender, RoutedEventArgs e) => ShowPage(protection: false);

        private void ShowPage(bool protection)
        {
            HomePage.Visibility = protection ? Visibility.Collapsed : Visibility.Visible;
            ProtectionPage.Visibility = protection ? Visibility.Visible : Visibility.Collapsed;
            TextElement.SetForeground(ChromePanel, protection ? Brushes.White : (Brush)FindResource("InkBrush"));
            (protection ? BackButton : ProtectionButton).Focus();
        }

        private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragMove();
    }
}
