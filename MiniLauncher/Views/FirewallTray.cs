using System.Net;
using System.Net.NetworkInformation;
using System.Windows.Threading;
using MiniLauncher.Services;
using Forms = System.Windows.Forms;

namespace MiniLauncher.Views
{
    /// <summary>
    /// The tray icon shown while the game runs (the launcher window is hidden then). Its one switch turns the
    /// strict firewall on and off during play. Create and dispose it on the UI thread.
    /// </summary>
    public sealed class FirewallTray : IDisposable
    {
        private const string Title = "MiniLauncher";

        private readonly IReadOnlyList<string> _executables;
        private readonly GameProxy? _proxy;
        private readonly LogSink _log;
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
        private readonly HashSet<string> _blocked = [];
        private readonly Forms.ToolStripMenuItem _item;
        private readonly Forms.ToolStripMenuItem _readBlockItem;
        private readonly Forms.ToolStripMenuItem _inviteBlockItem;
        private readonly Forms.ToolStripMenuItem _officialOnlyItem;
        private readonly Forms.ToolStripMenuItem _allowLastItem;
        private readonly Forms.ToolStripMenuItem _friendListItem;
        private readonly Forms.NotifyIcon _icon;
        private string? _lastUnlisted;
        private StrictFirewall? _firewall;
        private bool _disposed;

        public FirewallTray(IReadOnlyList<string> executables, GameProxy? proxy, LogSink log, Action openLog)
        {
            _executables = executables;
            _proxy = proxy;
            _log = log;

            _item = new Forms.ToolStripMenuItem("Tường lửa nghiêm ngặt (chơi một mình)");
            _item.Click += async (_, _) => await ToggleAsync();
            _readBlockItem = new Forms.ToolStripMenuItem("Chặn đọc trình duyệt và Discord");
            _readBlockItem.Click += async (_, _) => await ToggleReadBlockAsync();
            _inviteBlockItem = new Forms.ToolStripMenuItem("Chặn lời mời");
            _inviteBlockItem.Click += (_, _) => ToggleInviteBlock();
            _officialOnlyItem = new Forms.ToolStripMenuItem("Chỉ máy chủ Mini World");
            _officialOnlyItem.Click += (_, _) => ToggleOfficialOnly();
            _allowLastItem = new Forms.ToolStripMenuItem { Visible = false };
            _allowLastItem.Click += (_, _) => AllowLastUnlisted();
            _friendListItem = new Forms.ToolStripMenuItem("    Vẫn hiện danh sách bạn bè");
            _friendListItem.Click += (_, _) => ToggleFriendList();
            var emergency = new Forms.ToolStripMenuItem("Khẩn cấp: dừng game và lưu dấu vết") { Tag = TrayMenuRenderer.Danger };
            emergency.Click += (_, _) => EmergencyController.Fire("người dùng bấm Khẩn cấp (tray)", manual: true);
            var menu = TrayMenuRenderer.CreateMenu();
            menu.Items.Add(TrayMenuRenderer.Header("Mạng"));
            menu.Items.Add(_officialOnlyItem);
            menu.Items.Add(_allowLastItem);
            menu.Items.Add(_item);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(TrayMenuRenderer.Header("Máy tính của bạn"));
            menu.Items.Add(_readBlockItem);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(TrayMenuRenderer.Header("Bạn bè và lời mời"));
            menu.Items.Add(_inviteBlockItem);
            menu.Items.Add(_friendListItem);
            menu.Items.Add(new Forms.ToolStripSeparator());
            var openLogItem = new Forms.ToolStripMenuItem("Mở Nhật ký");
            openLogItem.Click += (_, _) => openLog();
            menu.Items.Add(openLogItem);
            menu.Items.Add(emergency);
            _icon = new Forms.NotifyIcon { ContextMenuStrip = menu, Visible = true };
            using (var stream = System.Windows.Application.GetResourceStream(
                       new Uri("pack://application:,,,/MiniLauncher;component/Assets/Icons/icon.ico")).Stream)
                _icon.Icon = new System.Drawing.Icon(stream);
            ShowState();
            ShowReadBlockState();
            // The invite-channel block only works through the proxy, so it is only usable when the filter is on.
            _inviteBlockItem.Enabled = _proxy != null;
            _inviteBlockItem.Checked = _proxy?.BlockInviteChannel ?? false;
            _friendListItem.Enabled = _inviteBlockItem.Checked; // only matters while the channel is refused
            _friendListItem.Checked = _proxy?.AllowFriendList ?? false;
            _officialOnlyItem.Enabled = _proxy != null;
            _officialOnlyItem.Checked = _proxy?.OfficialOnly ?? false;
            if (_proxy != null)
                _proxy.OnUnlisted = host => _dispatcher.BeginInvoke(() => OnUnlisted(host));
        }

        internal Forms.ContextMenuStrip Menu => _icon.ContextMenuStrip!;

        /// <summary>Shows a warning balloon. Call on the UI thread.</summary>
        public void Warn(string text) => Notify(text, Forms.ToolTipIcon.Warning);

        private void ToggleFriendList()
        {
            if (_proxy == null) return;
            _proxy.AllowFriendList = !_proxy.AllowFriendList;
            LockdownSettings.FriendListOn = _proxy.AllowFriendList; // remember for next launch
            _friendListItem.Checked = _proxy.AllowFriendList;
            _log.Network($"Friend list while invites are refused: {(_proxy.AllowFriendList ? "ON" : "OFF")}");
        }

        private void ToggleOfficialOnly()
        {
            if (_proxy == null) return;
            _proxy.OfficialOnly = !_proxy.OfficialOnly;
            LockdownSettings.OfficialOnlyOn = _proxy.OfficialOnly; // remember for next launch
            _officialOnlyItem.Checked = _proxy.OfficialOnly;
            if (!_proxy.OfficialOnly) _allowLastItem.Visible = false;
            _log.Network($"Official servers only: {(_proxy.OfficialOnly ? "ON" : "OFF")}");
            Notify(_proxy.OfficialOnly
                ? "Game chỉ vào được máy chủ Mini World. Địa chỉ khác bị từ chối."
                : "Đã tắt. Game vào được mọi địa chỉ, trừ các trang chứa mã độc đã biết.", Forms.ToolTipIcon.Info);
        }

        private void OnUnlisted(string host)
        {
            if (_disposed || _proxy is not { OfficialOnly: true }) return;
            _lastUnlisted = host;
            _allowLastItem.Text = $"Cho phép {host} trong lần chơi này";
            _allowLastItem.Visible = true;
            Notify($"Đã từ chối địa chỉ lạ: {host}. Nếu phòng bạn tin tưởng không vào được, bấm chuột phải vào " +
                   "biểu tượng này để cho phép. Nếu không chắc, cứ để chặn.", Forms.ToolTipIcon.Warning);
        }

        private void AllowLastUnlisted()
        {
            if (_proxy == null || _lastUnlisted == null) return;
            _proxy.AllowForSession(_lastUnlisted);
            _allowLastItem.Visible = false;
            _log.Network($"Allowed for this session by the player: {_lastUnlisted}");
        }

        private async Task ToggleAsync()
        {
            _item.Enabled = false;
            try
            {
                if (_firewall != null)
                {
                    TurnOff();
                    _log.Network("Strict firewall off");
                    Notify("Đã tắt tường lửa nghiêm ngặt.", Forms.ToolTipIcon.Info);
                    return;
                }

                var ranges = await Task.Run(() => IpAllowlist.Build(DnsServers()));
                var firewall = await StrictFirewall.StartAsync(_executables, ranges,
                    onBlocked: entry => _dispatcher.BeginInvoke(() => OnBlocked(entry)),
                    onLost: () => _dispatcher.BeginInvoke(OnLost));
                if (_disposed) // the game exited while the administrator prompt was open
                {
                    firewall.Dispose();
                    return;
                }
                _firewall = firewall;
                if (_proxy != null) _proxy.StrictRanges = ranges;
                _log.Network($"Strict firewall on, {ranges.Count} ranges allowed");
                Notify("Đã bật tường lửa nghiêm ngặt. Game chỉ vào được máy chủ chính thức.", Forms.ToolTipIcon.Info);
            }
            catch (OperationCanceledException)
            {
                _log.Network("Strict firewall not started: administrator prompt declined");
            }
            catch (Exception ex)
            {
                _log.Warn($"Strict firewall failed: {ex.Message}");
                Notify($"Không bật được tường lửa nghiêm ngặt, hiện đang TẮT: {ex.Message}", Forms.ToolTipIcon.Error);
            }
            finally
            {
                if (!_disposed) ShowState();
            }
        }

        // Toggle the No-Read-Up read-block on sensitive folders (browser profiles, Discord). Applying it runs
        // icacls over those trees, which can take a little while, so it is done off the UI thread with the menu
        // item disabled. Reversible: toggling off restores normal read access.
        private async Task ToggleReadBlockAsync()
        {
            _readBlockItem.Enabled = false;
            try
            {
                if (SensitiveFolderGuard.HasBlocks())
                {
                    await Task.Run(() => SensitiveFolderGuard.Restore(_log));
                    Notify("Đã bỏ chặn: trình duyệt/Discord đọc lại bình thường.", Forms.ToolTipIcon.Info);
                }
                else
                {
                    int candidates = SensitiveFolderGuard.SensitiveFolders(includeDocuments: false).Count;
                    var done = await Task.Run(() => SensitiveFolderGuard.Block(includeDocuments: false, _log));
                    if (done.Count > 0)
                        Notify($"Đã chặn game đọc {done.Count} thư mục nhạy cảm (đã kiểm chứng). " +
                               "Nếu trình duyệt lỗi, tắt lại mục này.", Forms.ToolTipIcon.Info);
                    else if (candidates > 0)
                        Notify("KHÔNG chặn được (xem Nhật ký). Chưa được bảo vệ.", Forms.ToolTipIcon.Warning);
                    else
                        Notify("Không tìm thấy thư mục trình duyệt/Discord để chặn.", Forms.ToolTipIcon.Info);
                }
            }
            catch (Exception ex) { _log.Warn($"read-block toggle failed: {ex.Message}"); }
            finally { if (!_disposed) ShowReadBlockState(); }
        }

        private void ShowReadBlockState()
        {
            try
            {
                _readBlockItem.Enabled = true;
                _readBlockItem.Checked = SensitiveFolderGuard.HasBlocks();
            }
            catch { /* best-effort menu state */ }
        }

        // Toggle refusing the team-invite / friend push channel at the proxy. Needs the network filter (proxy) on,
        // since that is what sees and refuses the channel; without it there is nothing to toggle.
        private void ToggleInviteBlock()
        {
            if (_proxy == null)
            {
                Notify("Cần bật 'Lọc mạng của game' trước khi vào game thì mới chặn được lời mời.", Forms.ToolTipIcon.Warning);
                return;
            }
            _proxy.BlockInviteChannel = !_proxy.BlockInviteChannel;
            LockdownSettings.InviteBlockOn = _proxy.BlockInviteChannel; // remember for next launch
            _inviteBlockItem.Checked = _proxy.BlockInviteChannel;
            _friendListItem.Enabled = _proxy.BlockInviteChannel;
            if (_proxy.BlockInviteChannel)
            {
                _log.Network("Invite channel block ON (team-invite/friend push refused)");
                Notify("Đã bật chặn kênh lời mời/bạn bè. Cách chặn đầy đủ (gồm cả chặn cổng gateway) chỉ áp " +
                       "dụng khi MỞ LẠI game — nếu game đang mở, hãy mở lại. Chỉ coi là chắc chắn chặn được khi " +
                       "nhật ký hiện dòng 'INVITE CHANNEL BLOCKED'.", Forms.ToolTipIcon.Info);
            }
            else
            {
                _log.Network("Invite channel block OFF");
                Notify("Đã mở lại kênh lời mời/bạn bè.", Forms.ToolTipIcon.Info);
            }
        }

        private void OnBlocked(string entry)
        {
            if (_blocked.Add(entry)) _log.Network($"STRICT BLOCKED {entry}");
        }

        // The helper ended on its own, so Windows has already removed the filters. Say so: a firewall that
        // silently stops protecting is worse than none.
        private void OnLost()
        {
            if (_disposed || _firewall == null) return;
            TurnOff();
            ShowState();
            _log.Warn("Strict firewall stopped unexpectedly");
            Notify("Tường lửa nghiêm ngặt dừng đột ngột, hiện đang TẮT.", Forms.ToolTipIcon.Warning);
        }

        private void TurnOff()
        {
            _firewall?.Dispose();
            _firewall = null;
            if (_proxy != null) _proxy.StrictRanges = null;
        }

        private void ShowState()
        {
            _item.Enabled = true;
            _item.Checked = _firewall != null;
            _icon.Text = _firewall != null ? $"{Title}: tường lửa nghiêm ngặt đang bật" : $"{Title}: đang canh game";
        }

        private void Notify(string text, Forms.ToolTipIcon icon)
        {
            if (!_disposed) _icon.ShowBalloonTip(5000, Title, text, icon);
        }

        private static IEnumerable<IPAddress> DnsServers() =>
            NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().DnsAddresses)
                .Distinct().ToArray();

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            TurnOff();
            _icon.Visible = false;
            _icon.ContextMenuStrip?.Dispose();
            _icon.Dispose();
        }
    }
}
