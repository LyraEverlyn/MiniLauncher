using System.Net;
using System.Net.NetworkInformation;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace MiniLauncher.Services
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
        private readonly Action<string> _log;
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
        private readonly HashSet<string> _blocked = [];
        private readonly Forms.ToolStripMenuItem _item;
        private readonly Forms.NotifyIcon _icon;
        private StrictFirewall? _firewall;
        private bool _disposed;

        public FirewallTray(IReadOnlyList<string> executables, GameProxy? proxy, Action<string> log)
        {
            _executables = executables;
            _proxy = proxy;
            _log = log;

            _item = new Forms.ToolStripMenuItem("Strict firewall (solo mode)");
            _item.Click += async (_, _) => await ToggleAsync();
            var emergency = new Forms.ToolStripMenuItem("🚨 Khẩn cấp — dừng & lưu dấu vết");
            emergency.Click += (_, _) => EmergencyController.Fire("người dùng bấm Khẩn cấp (tray)", manual: true);
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add(_item);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(emergency);
            _icon = new Forms.NotifyIcon { ContextMenuStrip = menu, Visible = true };
            using (var stream = System.Windows.Application.GetResourceStream(
                       new Uri("pack://application:,,,/Assets/Icons/icon.ico")).Stream)
                _icon.Icon = new System.Drawing.Icon(stream);
            ShowState();
        }

        private async Task ToggleAsync()
        {
            _item.Enabled = false;
            try
            {
                if (_firewall != null)
                {
                    TurnOff();
                    _log("Strict firewall off");
                    Notify("Strict firewall is off. The game can connect anywhere.", Forms.ToolTipIcon.Info);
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
                _log($"Strict firewall on, {ranges.Count} ranges allowed");
                Notify("Strict firewall is on. The game can only reach the official servers.", Forms.ToolTipIcon.Info);
            }
            catch (OperationCanceledException)
            {
                _log("Strict firewall not started: administrator prompt declined");
            }
            catch (Exception ex)
            {
                _log($"Strict firewall failed: {ex.Message}");
                Notify($"Strict firewall could not start and is OFF: {ex.Message}", Forms.ToolTipIcon.Error);
            }
            finally
            {
                if (!_disposed) ShowState();
            }
        }

        private void OnBlocked(string entry)
        {
            if (_blocked.Add(entry)) _log($"STRICT BLOCKED {entry}");
        }

        // The helper ended on its own, so Windows has already removed the filters. Say so: a firewall that
        // silently stops protecting is worse than none.
        private void OnLost()
        {
            if (_disposed || _firewall == null) return;
            TurnOff();
            ShowState();
            _log("Strict firewall stopped unexpectedly");
            Notify("Strict firewall stopped unexpectedly and is OFF.", Forms.ToolTipIcon.Warning);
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
            _icon.Text = _firewall != null ? $"{Title}: strict firewall ON" : $"{Title}: strict firewall off";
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
