using MiniLauncher.Services;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace MiniWorldLauncher
{
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            VersionLabel.Text = $"MiniLauncher v{AppInfo.Version}";
            this.Loaded += MainWindow_Loaded;
        }
        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // Snapshot any game ALREADY running BEFORE the awaits below. The warning must fire only for a game
            // that was up when the launcher opened (= started outside the launcher). A game the player starts
            // DURING the update / file-check awaits is this launcher's own and must not be flagged — doing the
            // check only after the awaits false-warned on device (race between the slow file check and launch).
            List<string> preExisting;
            try { preExisting = GameGuard.RunningGameProcessNames(); }
            catch { preExisting = []; }

            await AutoUpdaterService.CheckAndApplyUpdateAsync();
            await VerifyGameFilesAsync();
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
                WriteGuardLog($"WARNING: game already running outside the launcher ({string.Join(", ", running)}) — unprotected");
                MessageBox.Show(
                    "Mini World đang chạy NGOÀI launcher nên KHÔNG được bảo vệ (không có guard, firewall hay watchdog).\n\n" +
                    "Để được bảo vệ: hãy thoát game, rồi mở lại bằng nút trong launcher này.\n\n" +
                    $"Tiến trình đang chạy: {string.Join(", ", running)}",
                    "Game đang chạy không được bảo vệ", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch { /* best-effort warning only */ }
        }

        // Checks the game folder against the trusted baseline (if one was captured) and warns if immutable
        // files were changed, removed, or if a new program/library appeared. Runs in the background and never
        // blocks the launcher; a game update legitimately trips this, so it is a warning, not a block.
        private async Task VerifyGameFilesAsync()
        {
            try
            {
                var manifest = await Task.Run(() => GameManifest.Load());
                if (manifest == null) return; // no baseline captured yet

                string gameDir = MiniLauncher.Program.GameDir;
                if (!Directory.Exists(gameDir)) return;

                var report = await Task.Run(() => GameManifest.Verify(gameDir, manifest));
                if (report.Clean)
                {
                    WriteGuardLog($"Game-file check OK ({report.Checked} files verified)");
                    return;
                }

                WriteGuardLog($"Game-file check: {report.Modified.Count} modified, {report.Missing.Count} missing, " +
                    $"{report.UnexpectedExecutables.Count} unexpected");
                foreach (string f in report.Modified) WriteGuardLog("  MODIFIED " + f);
                foreach (string f in report.Missing) WriteGuardLog("  MISSING " + f);
                foreach (string f in report.UnexpectedExecutables) WriteGuardLog("  UNEXPECTED " + f);

                static string Section(string title, List<string> items) => items.Count == 0 ? "" :
                    $"\n\n{title}:\n" + string.Join("\n", items.Take(15).Select(x => "  " + x)) +
                    (items.Count > 15 ? $"\n  …(+{items.Count - 15} more)" : "");

                const string title = "MiniLauncher — game file check";
                var choice = MessageBox.Show(
                    "Some game files differ from the trusted baseline." +
                    Section("Changed", report.Modified) +
                    Section("Missing", report.Missing) +
                    Section("New program/library", report.UnexpectedExecutables) +
                    "\n\nDid you just update or reinstall the game?" +
                    "\n\n• Yes — trust these files and re-make the baseline. Do this ONLY after the " +
                    "install/update has fully finished, so a half-installed game is not trusted." +
                    "\n• No — keep the current baseline and treat this as a warning.",
                    title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

                if (choice == MessageBoxResult.Yes)
                {
                    try
                    {
                        int count = await Task.Run(() => GameManifest.Generate(gameDir));
                        WriteGuardLog($"Baseline re-made by user from the game-file check: {count} files");
                        MessageBox.Show($"Baseline updated — {count} files are now trusted.",
                            title, MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    catch (Exception ex)
                    {
                        WriteGuardLog($"Re-make baseline failed: {ex.Message}");
                        MessageBox.Show($"Could not re-make the baseline:\n{ex.Message}",
                            title, MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                }
            }
            catch (Exception ex) { WriteGuardLog($"Game-file check failed: {ex.Message}"); }
        }


        // ---- Emergency mode ("panic"): evidence first, then cut network, close game, quarantine, summarise ----

        private const int EmergencyHotkeyId = 0xBEEF;
        private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4;
        private const uint VK_F12 = 0x7B;
        private const int WM_HOTKEY = 0x0312;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            try
            {
                IntPtr handle = new WindowInteropHelper(this).Handle;
                HwndSource.FromHwnd(handle)?.AddHook(WndProc);
                // Ctrl+Alt+Shift+F12 — a global hotkey, so it fires even while the game has focus and the
                // launcher window is hidden. Kept as a backup for the "Shift + S O S" gesture below.
                RegisterHotKey(handle, EmergencyHotkeyId, MOD_CONTROL | MOD_ALT | MOD_SHIFT, VK_F12);

                // Raw Input (background sink) so the memorable gesture "hold Shift and type S O S" is seen even
                // while the game has focus. Raw Input only receives key events — it is not a hook into the game,
                // so it does not touch the game process (no injection / no ban risk).
                var rid = new RAWINPUTDEVICE
                {
                    usUsagePage = 0x01, // generic desktop
                    usUsage = 0x06,     // keyboard
                    dwFlags = RIDEV_INPUTSINK,
                    hwndTarget = handle,
                };
                RegisterRawInputDevices([rid], 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            }
            catch { /* the gesture/hotkey are a convenience; the tray item and log-window button still work */ }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY && wParam.ToInt32() == EmergencyHotkeyId)
            {
                EmergencyController.Fire("phím tắt khẩn cấp (Ctrl+Alt+Shift+F12)", manual: true);
                handled = true;
            }
            else if (msg == WM_INPUT)
            {
                HandleRawInput(lParam);
            }
            return IntPtr.Zero;
        }

        private void HandleRawInput(IntPtr hRawInput)
        {
            // Only look at keys while a game session is active — outside a session nothing is read.
            if (!EmergencyController.IsArmed) return;
            try
            {
                uint size = 0;
                GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref size, (uint)Marshal.SizeOf<RAWINPUTHEADER>());
                if (size == 0) return;
                IntPtr buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    if (GetRawInputData(hRawInput, RID_INPUT, buffer, ref size,
                            (uint)Marshal.SizeOf<RAWINPUTHEADER>()) != size) return;
                    var raw = Marshal.PtrToStructure<RAWINPUT>(buffer);
                    if (raw.header.dwType != RIM_TYPEKEYBOARD) return;
                    if ((raw.keyboard.Flags & RI_KEY_BREAK) != 0) return; // key-up: ignore

                    bool shiftDown = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                    if (_sos.KeyDown(raw.keyboard.VKey, shiftDown, DateTime.Now))
                        EmergencyController.Fire("cử chỉ khẩn cấp (Shift + S O S)", manual: true);
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            catch { /* a malformed raw-input packet must never crash the launcher */ }
        }

        private const int WM_INPUT = 0x00FF;
        private const uint RIDEV_INPUTSINK = 0x00000100;
        private const uint RID_INPUT = 0x10000003;
        private const uint RIM_TYPEKEYBOARD = 1;
        private const ushort RI_KEY_BREAK = 1;
        private const int VK_SHIFT = 0x10;

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE { public ushort usUsagePage, usUsage; public uint dwFlags; public IntPtr hwndTarget; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER { public uint dwType, dwSize; public IntPtr hDevice, wParam; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWKEYBOARD
        {
            public ushort MakeCode, Flags, Reserved, VKey;
            public uint Message, ExtraInformation;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUT { public RAWINPUTHEADER header; public RAWKEYBOARD keyboard; }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint num, uint size);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputData(IntPtr hRawInput, uint command, IntPtr data, ref uint size, uint headerSize);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        /// <summary>
        /// The emergency response. Runs synchronously (held by EmergencyController's latch so it runs once at a
        /// time): snapshot evidence, cut the game's network, close the game, quarantine auto-run files, then show
        /// a possible-theft alert and a plain summary. Safe to call from the hotkey, the tray, the log window, or
        /// a watchdog.
        /// </summary>
        private void TriggerEmergency(string reason, bool manual)
        {
            GameGuard? guard = _activeGuard;
            string exeDir = _activeExeDir;
            IReadOnlyList<string> dataDirs = _activeDataDirs;
            DateTime since = _sessionStartUtc;
            string evidenceDir = "";

            var gamePids = new List<int>();
            if (guard is { GamePid: > 0 }) gamePids.Add(guard.GamePid);

            var deps = new EmergencyMode.Deps
            {
                RecentLog = () => SystemSnapshot.TailLines(Diagnostics.GuardLogPath, 200),
                Processes = () => SystemSnapshot.RunningProcesses(),
                Connections = () => SystemSnapshot.TcpConnections(gamePids),
                ChangedFiles = () => SystemSnapshot.ChangedFilesSince(EmergencyRoots(exeDir, dataDirs), since),
                MakeEvidenceDir = () =>
                {
                    evidenceDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "MiniLauncher", "emergency", DateTime.Now.ToString("yyyyMMdd_HHmmss"));
                    Directory.CreateDirectory(evidenceDir);
                    return evidenceDir;
                },
                WriteEvidenceFile = (name, content) =>
                {
                    if (evidenceDir.Length > 0) File.WriteAllText(Path.Combine(evidenceDir, name), content);
                },
                CutNetwork = () =>
                {
                    string[] exes = GameGuard.FindGameExecutables(exeDir);
                    if (exes.Length > 0)
                        _emergencyFirewall = new GameFirewall(exes, Array.Empty<IpRange>(), WriteGuardLog, blockAll: true);
                },
                CloseGame = () => guard?.KillAll(reason),
                QuarantineAutoRun = () =>
                    DataWwwSweeper.Sweep(dataDirs, p => Quarantine.Isolate(p, WriteGuardLog), WriteGuardLog),
                Log = WriteGuardLog,
            };

            EmergencyReport report = EmergencyMode.Trigger(reason, deps);
            Dispatcher.Invoke(() => PresentEmergency(report, manual));
        }

        // The bounded set of locations worth checking for "files changed this session": the install folder and,
        // under each player-data folder, the loader subtrees + the folder root (not the huge per-map folders).
        private static List<(string, bool)> EmergencyRoots(string exeDir, IReadOnlyList<string> dataDirs)
        {
            var roots = new List<(string, bool)> { (exeDir, true) };
            foreach (string d in dataDirs)
            {
                roots.Add((d, false)); // top level only (debug.test/cmd, win_hotfix)
                roots.Add((Path.Combine(d, "data", "www"), true));
                roots.Add((Path.Combine(d, "data", "http", "ma"), true));
                roots.Add((Path.Combine(d, "data", "http", "photo"), true));
                roots.Add((Path.Combine(d, "data", "temp", "block_test_cfg"), true));
            }
            return roots;
        }

        private void PresentEmergency(EmergencyReport r, bool manual)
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

            // 3. Open the evidence folder so she can look.
            try
            {
                if (r.EvidenceDir.Length > 0 && Directory.Exists(r.EvidenceDir))
                    Process.Start(new ProcessStartInfo { FileName = r.EvidenceDir, UseShellExecute = true });
            }
            catch { /* opening Explorer is best-effort */ }
        }

        private void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left) this.DragMove();
        }
        private void Minimize_Click(object sender, RoutedEventArgs e) => this.WindowState = WindowState.Minimized;
        private void Close_Click(object sender, RoutedEventArgs e) => this.Close();

        private LogWindow? _logWindow;

        // State of the active game session, so the emergency handler (hotkey/tray/watchdog) can reach it.
        private GameGuard? _activeGuard;
        private string _activeExeDir = "";
        private IReadOnlyList<string> _activeDataDirs = [];
        private DateTime _sessionStartUtc;
        private GameFirewall? _emergencyFirewall;
        private readonly SosSequence _sos = new();

        // When the game is force-closed for reaching a blocked (payload) host, save the recent requests it made
        // through the proxy to the evidence folder — the plain-HTTP request just before the blocked one often
        // shows what delivered the payload (e.g. a friend-status / room-join fetch). Best-effort; never throws.
        private DateTime _lastBlockEvidence = DateTime.MinValue;

        private void DumpBlockedRequestEvidence(string host, GameProxy? proxy)
        {
            try
            {
                // One file per burst: a single trigger often hits the same host several times in a second or two
                // (e.g. 3 GitHub attempts). The first file already holds the request history that led up to it, so
                // skip the repeats instead of writing three near-identical files.
                if ((DateTime.Now - _lastBlockEvidence).TotalSeconds < 5) return;
                _lastBlockEvidence = DateTime.Now;

                var requests = proxy?.RecentRequests() ?? [];
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiniLauncher", "evidence");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, $"block_{DateTime.Now:yyyyMMdd_HHmmss_fff}.txt");
                var lines = new List<string>
                {
                    $"Blocked-host event — the game tried to reach a blocked (payload) host: {host}",
                    "(The download was refused. The game is closed too unless 'Kill on attack' is off / rescue mode.)",
                    $"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                    "",
                    "Requests the game made through the proxy just before (oldest first; HTTPS shows host only,",
                    "plain HTTP shows the full URL with sensitive query values redacted):",
                    "",
                };
                lines.AddRange(requests);
                File.WriteAllText(file, string.Join(Environment.NewLine, lines));
                WriteGuardLog($"Saved request evidence to {file}");
            }
            catch (Exception ex) { WriteGuardLog($"Could not save request evidence: {ex.Message}"); }
        }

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
            _logWindow = new LogWindow();
            _logWindow.Closed += (_, _) => _logWindow = null;
            _logWindow.Show();
        }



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

        private static readonly string GuardLogPath = Diagnostics.GuardLogPath;

        private static void WriteGuardLog(string message) => Diagnostics.Log(message);

        private string? _origLaunchText;
        /// <summary>Show a one-line status on the (disabled) Launch button during a slow step; null restores it.</summary>
        private void SetLaunchStatus(string? status)
        {
            if (status != null)
            {
                _origLaunchText ??= LaunchButton.Content as string;
                LaunchButton.Content = status;
            }
            else if (_origLaunchText != null)
            {
                LaunchButton.Content = _origLaunchText;
                _origLaunchText = null;
            }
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
                bool netFilter = NetFilterCheckBox.IsChecked == true;
                bool killSwitch = KillSwitchCheckBox.IsChecked == true;
                bool blockTelemetry = TelemetryBlockCheckBox.IsChecked == true;
                // Record the real running build + settings at each launch, so guard.log always shows which
                // version is in use (the Windows installed-apps list is stuck at the installer's 1.1.0).
                WriteGuardLog($"=== MiniLauncher v{AppInfo.Version} launch — strict={strict}, netFilter={netFilter}, " +
                              $"killSwitch={killSwitch}, telemetry={blockTelemetry} ===");

                GameProxy? proxy = null;
                FileDropWatchdog? dropWatchdog = null;
                PersistenceWatchdog? persistenceWatchdog = null;
                DevBridgeWatchdog? devBridgeWatchdog = null;
                WmiSpawnWatchdog? spawnWatchdog = null;
                GameGuard? guard = null;
                FirewallTray? tray = null;
                InviteGatewayFirewall? inviteFirewall = null;
                List<string> sweptWww = [];
                _sessionStartUtc = DateTime.UtcNow;
                _activeExeDir = exeDir;
                try
                {
                    // Before the game process is created, sweep its data\www cache for a file the game would
                    // load+run at startup (the persistence trick an in-game payload uses to re-run itself every
                    // launch). Any such file is quarantined so this launch cannot load it. Runs regardless of the
                    // toggles because it is a pre-launch cleanup, not an active kill.
                    var dataDirs = MiniLauncher.Program.GameDataFolders();
                    _activeDataDirs = dataDirs;
                    sweptWww = DataWwwSweeper.Sweep(dataDirs, p => Quarantine.Isolate(p, WriteGuardLog), WriteGuardLog);
                    if (sweptWww.Count > 0)
                        WriteGuardLog($"data\\www pre-launch sweep quarantined {sweptWww.Count} suspicious file(s)");

                    // Start the local filtering proxy and point the game's network at it. Done before the game
                    // process is created so the child inherits the proxy environment variables. In kill-switch
                    // mode a blocked host force-closes the game.
                    if (netFilter)
                    {
                        proxy = new GameProxy(HostFilter.Default(), WriteGuardLog,
                            onBlocked: host =>
                            {
                                // Save the requests leading up to the block BEFORE anything else, so we can see
                                // what delivered the payload (e.g. a /server/friend fetch right before a GitHub
                                // call) — this happens whether or not we close the game.
                                DumpBlockedRequestEvidence(host, proxy);
                                // The DOWNLOAD is already refused by the proxy regardless. Closing the game on top
                                // of that is the "Kill on attack" behaviour (its tooltip lists "reaching a blocked
                                // host"); with that unticked the game is left open — the "rescue" mode that lets a
                                // targeted account log in to change its password / remove a hostile friend while
                                // the payload still cannot download.
                                if (killSwitch)
                                    guard?.KillAll($"game tried to reach a blocked host: {host}");
                                else
                                    WriteGuardLog($"Blocked host {host} — download refused; game left OPEN " +
                                                  "('Kill on attack' is off, rescue mode)");
                            },
                            blockTelemetry: blockTelemetry);
                        // Apply the saved invite-channel choice BEFORE the game starts, so if it is on the push
                        // channel is refused from the first connection (the tray can only toggle it afterwards).
                        proxy.BlockInviteChannel = LockdownSettings.InviteBlockOn;
                        if (proxy.BlockInviteChannel)
                        {
                            WriteGuardLog("Invite channel block ON (saved setting) — team-invite/friend push refused");
                            // Backup to the proxy's /minilb/ path block: the game fetches the gateway over HTTP
                            // (proxy can refuse) then opens a RAW socket to it (proxy can't see). Block those
                            // gateway ports at the WFP layer for the game's exes. Independent of strict mode; a
                            // failure here never blocks launch. The gateway port is server-supplied, so this is a
                            // backup — the proxy path match is the primary control.
                            inviteFirewall = InviteGatewayFirewall.TryStart(
                                GameGuard.FindGameExecutables(exeDir), InviteGatewayFirewall.DefaultPorts, WriteGuardLog);
                        }
                        string address = $"http://127.0.0.1:{proxy.Port}";
                        foreach (string name in new[] { "http_proxy", "https_proxy", "all_proxy",
                                                        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" })
                            Environment.SetEnvironmentVariable(name, address);
                        WriteGuardLog($"Network filter on, proxy {address}");
                    }

                    // Put the game at Windows' lowest trust level (Low integrity). A Low process can't write
                    // outside folders it is allowed to, so we first label the game's own folders Low (one-time,
                    // via icacls) so the game itself can still save; new files it creates inherit that label.
                    // If Low ever stops the game running, set lowIntegrity:false below to fall back to Medium.
                    const bool lowIntegrity = true;
                    if (lowIntegrity && !GameFolderIntegrity.HasLabels())
                    {
                        var toLabel = new List<string> { exeDir };
                        toLabel.AddRange(dataDirs);
                        // First-run labelling walks every game file (tens of thousands) and can take minutes.
                        // Run it OFF the UI thread so the launcher window keeps pumping messages — otherwise the
                        // frozen message queue overflows and the process crashes with Win32 1816 "Not enough
                        // quota" (seen on device). The Launch button is already disabled for the whole launch.
                        WriteGuardLog("Low-integrity: labelling game folders (one-time, this can take a few minutes)…");
                        SetLaunchStatus("Đang khoá thư mục game (lần đầu, có thể mất vài phút)…");
                        var labelled = await Task.Run(() => GameFolderIntegrity.LabelLow(toLabel, WriteGuardLog));
                        SetLaunchStatus(null);
                        WriteGuardLog($"Low-integrity: labelled {labelled.Count} game folder(s) so the Low game can still write");
                    }

                    WriteGuardLog($"Game started, strict={strict}, netFilter={netFilter}, killSwitch={killSwitch}");
                    // deElevate: the launcher runs as admin, but the game must NOT inherit that — start it with a
                    // normal-user token so code that gets into the game cannot act as admin on the PC.
                    guard = GameGuard.Start(exePath, arguments, strict, WriteGuardLog,
                        killOnForeign: killSwitch, deElevate: true, lowIntegrity: lowIntegrity);
                    _activeGuard = guard;

                    // Arm the emergency response (hotkey / tray / log-window button / auto-trigger) for this
                    // session. Cleared in the finally when the game exits.
                    EmergencyController.Handler = TriggerEmergency;

                    // Catch processes spawned through WMI/COM/scheduled task, which are NOT children of the game
                    // and so slip past the job object entirely. It always logs+warns; in kill-switch mode a clear
                    // spawn kills that process and runs the emergency response (evidence + close + theft alert).
                    spawnWatchdog = new WmiSpawnWatchdog(
                        new[] { Environment.ProcessId, guard.GamePid },
                        killOnDetect: killSwitch,
                        onAttack: killSwitch ? reason => EmergencyController.Fire(reason) : null,
                        WriteGuardLog);

                    // In kill-switch mode, a dropped executable (or a loose hotfix/debug script) is quarantined
                    // (moved out of the folder so it cannot be run/reloaded later) and the game is force-closed.
                    // Watch both the install folder (executables) and the per-account data folders
                    // (miniworddata410/999 — where the loose scripts the main VM reloads actually live).
                    if (killSwitch)
                    {
                        var watchDirs = new List<string> { exeDir };
                        watchDirs.AddRange(MiniLauncher.Program.GameDataFolders());
                        WriteGuardLog($"Watching for dropped files in: {string.Join(", ", watchDirs)}");

                        dropWatchdog = new FileDropWatchdog(watchDirs, (path, reason) =>
                        {
                            Quarantine.Isolate(path, WriteGuardLog);
                            EmergencyController.Fire(reason);
                        });

                        // Also watch the logon-persistence spots outside the game folder. A new program in the
                        // Startup folder is a clear attack sign (quarantine + force-close); a Run-key change is
                        // noisier, so it is logged and warned about but does not force-close on its own.
                        persistenceWatchdog = new PersistenceWatchdog(hit =>
                        {
                            WriteGuardLog($"PERSISTENCE: {hit.Reason}");
                            if (hit.IsFile) Quarantine.Isolate(hit.Target, WriteGuardLog);
                            if (hit.ForceClose) EmergencyController.Fire(hit.Reason);
                        }, WriteGuardLog);

                        // Watch for the game dialing Mini World's dev/studio hub (120.24.63.165) — the
                        // WebSocket that carries the dohttp/dostring remote-code channel. A retail client
                        // never connects there. For this one case the game is NOT force-closed: the
                        // connection is cut and logged/warned instead, so legitimate studio use is only
                        // interrupted, not killed. The clearer attack signs above still force-close.
                        devBridgeWatchdog = new DevBridgeWatchdog(log: WriteGuardLog);
                        WriteGuardLog("Watching for dev-bridge hub connections (cut + warn, not close): " +
                                      string.Join(", ", DevBridgeWatchdog.DefaultHubIps));
                    }

                    // The strict firewall is off until the player turns it on from the tray icon.
                    tray = new FirewallTray(GameGuard.FindGameExecutables(exeDir), proxy, WriteGuardLog);

                    // Show the live log so the player can watch what the guard blocks while playing.
                    ShowLogWindow();

                    // The launcher stays in the background to guard the game until it exits.
                    this.Hide();
                    var blocked = await guard.Completion;

                    var blockedHosts = proxy?.BlockedHosts ?? [];
                    WriteGuardLog($"Game exited, kill={guard.KillReason ?? "(none)"}, {blocked.Count} programs blocked, " +
                        $"{blockedHosts.Count} hosts blocked, proxy saw {proxy?.ConnectionCount ?? 0} connections");

                    string? devBridgeContact = devBridgeWatchdog?.ContactReason;
                    if (guard.KillReason != null || blocked.Count > 0 || blockedHosts.Count > 0
                        || devBridgeContact != null || sweptWww.Count > 0)
                    {
                        var parts = new System.Collections.Generic.List<string>();
                        if (sweptWww.Count > 0)
                            parts.Add($"Removed {sweptWww.Count} suspicious file(s) from the game's data\\www cache " +
                                "before launch (quarantined for review):\n" +
                                string.Join("\n", sweptWww.Take(10).Select(p => "  " + p)) +
                                (sweptWww.Count > 10 ? $"\n  …(+{sweptWww.Count - 10} more)" : ""));
                        if (guard.KillReason != null)
                            parts.Add($"The game was force-closed because {guard.KillReason}.");
                        if (devBridgeContact != null)
                            parts.Add($"Cut the game's connection to the dev-bridge hub: {devBridgeContact}");
                        if (blocked.Count > 0)
                            parts.Add("Programs the game tried to start (blocked):\n" + string.Join("\n",
                                blocked.GroupBy(p => p, StringComparer.OrdinalIgnoreCase)
                                       .Select(g => $"  {g.Key} (x{g.Count()})")));
                        if (blockedHosts.Count > 0)
                            parts.Add("Network hosts the game tried to reach (blocked):\n" +
                                string.Join("\n", blockedHosts.Select(h => $"  {h}")));
                        MessageBox.Show($"{string.Join("\n\n", parts)}\n\nLog: {GuardLogPath}",
                                        "MiniLauncher", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
                finally
                {
                    EmergencyController.Handler = null;
                    _sos.Reset();
                    _activeGuard = null;
                    tray?.Dispose();
                    dropWatchdog?.Dispose();
                    persistenceWatchdog?.Dispose();
                    devBridgeWatchdog?.Dispose();
                    spawnWatchdog?.Dispose();
                    guard?.Dispose();
                    proxy?.Dispose();
                    inviteFirewall?.Dispose();
                    _emergencyFirewall?.Dispose();
                    _emergencyFirewall = null;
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