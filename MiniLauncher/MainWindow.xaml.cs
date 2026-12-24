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
        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            await AutoUpdaterService.CheckAndApplyUpdateAsync();
            await VerifyGameFilesAsync();
            WarnIfGameRunningUnprotected();
        }

        // If the game is already running when the launcher opens, it was started OUTSIDE the launcher and so has
        // none of its protection (no guard, no firewall, no watchdogs). Warn so the player can close it and
        // re-launch through the launcher.
        private void WarnIfGameRunningUnprotected()
        {
            try
            {
                var running = GameGuard.RunningGameProcessNames();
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


        private void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left) this.DragMove();
        }
        private void Minimize_Click(object sender, RoutedEventArgs e) => this.WindowState = WindowState.Minimized;
        private void Close_Click(object sender, RoutedEventArgs e) => this.Close();

        private LogWindow? _logWindow;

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

                GameProxy? proxy = null;
                FileDropWatchdog? dropWatchdog = null;
                PersistenceWatchdog? persistenceWatchdog = null;
                DevBridgeWatchdog? devBridgeWatchdog = null;
                WmiSpawnWatchdog? spawnWatchdog = null;
                GameGuard? guard = null;
                FirewallTray? tray = null;
                List<string> sweptWww = [];
                try
                {
                    // Before the game process is created, sweep its data\www cache for a file the game would
                    // load+run at startup (the persistence trick an in-game payload uses to re-run itself every
                    // launch). Any such file is quarantined so this launch cannot load it. Runs regardless of the
                    // toggles because it is a pre-launch cleanup, not an active kill.
                    var dataDirs = new List<string>();
                    foreach (string id in new[] { "410", "999", "110" })
                    {
                        string d = Path.Combine(appDataPath, $"miniworddata{id}");
                        if (Directory.Exists(d)) dataDirs.Add(d);
                    }
                    sweptWww = DataWwwSweeper.Sweep(dataDirs, p => Quarantine.Isolate(p, WriteGuardLog), WriteGuardLog);
                    if (sweptWww.Count > 0)
                        WriteGuardLog($"data\\www pre-launch sweep quarantined {sweptWww.Count} suspicious file(s)");

                    // Start the local filtering proxy and point the game's network at it. Done before the game
                    // process is created so the child inherits the proxy environment variables. In kill-switch
                    // mode a blocked host force-closes the game.
                    if (netFilter)
                    {
                        proxy = new GameProxy(HostFilter.Default(), WriteGuardLog,
                            onBlocked: host => guard?.KillAll($"game tried to reach a blocked host: {host}"));
                        string address = $"http://127.0.0.1:{proxy.Port}";
                        foreach (string name in new[] { "http_proxy", "https_proxy", "all_proxy",
                                                        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" })
                            Environment.SetEnvironmentVariable(name, address);
                        WriteGuardLog($"Network filter on, proxy {address}");
                    }

                    WriteGuardLog($"Game started, strict={strict}, netFilter={netFilter}, killSwitch={killSwitch}");
                    guard = GameGuard.Start(exePath, arguments, strict, WriteGuardLog, killOnForeign: killSwitch);

                    // Catch processes spawned through WMI/COM/scheduled task, which are NOT children of the game
                    // and so slip past the job object entirely. It always logs+warns; in kill-switch mode it also
                    // kills the spawned process and force-closes the game.
                    spawnWatchdog = new WmiSpawnWatchdog(
                        new[] { Environment.ProcessId, guard.GamePid },
                        killOnDetect: killSwitch,
                        onAttack: killSwitch ? reason => guard!.KillAll(reason) : null,
                        WriteGuardLog);

                    // In kill-switch mode, a dropped executable (or a loose hotfix/debug script) is quarantined
                    // (moved out of the folder so it cannot be run/reloaded later) and the game is force-closed.
                    // Watch both the install folder (executables) and the per-account data folders
                    // (miniworddata410/999 — where the loose scripts the main VM reloads actually live).
                    if (killSwitch)
                    {
                        var watchDirs = new List<string> { exeDir };
                        foreach (string id in new[] { "410", "999" })
                        {
                            string dataDir = Path.Combine(appDataPath, $"miniworddata{id}");
                            if (Directory.Exists(dataDir)) watchDirs.Add(dataDir);
                        }
                        WriteGuardLog($"Watching for dropped files in: {string.Join(", ", watchDirs)}");

                        dropWatchdog = new FileDropWatchdog(watchDirs, (path, reason) =>
                        {
                            Quarantine.Isolate(path, WriteGuardLog);
                            guard.KillAll(reason);
                        });

                        // Also watch the logon-persistence spots outside the game folder. A new program in the
                        // Startup folder is a clear attack sign (quarantine + force-close); a Run-key change is
                        // noisier, so it is logged and warned about but does not force-close on its own.
                        persistenceWatchdog = new PersistenceWatchdog(hit =>
                        {
                            WriteGuardLog($"PERSISTENCE: {hit.Reason}");
                            if (hit.IsFile) Quarantine.Isolate(hit.Target, WriteGuardLog);
                            if (hit.ForceClose) guard.KillAll(hit.Reason);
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
                    tray?.Dispose();
                    dropWatchdog?.Dispose();
                    persistenceWatchdog?.Dispose();
                    devBridgeWatchdog?.Dispose();
                    spawnWatchdog?.Dispose();
                    guard?.Dispose();
                    proxy?.Dispose();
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