using System.Diagnostics;
using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Where the game lives and which programs are its own. The guard, the firewalls and the dev-bridge watchdog
    /// all read the same list here, so a program can never count as the game in one of them and not in another.
    /// </summary>
    public static class GameInstall
    {
        private static readonly string[] ExecutableNames =
        [
            "MiniGameApp.exe",
            "minigameapppc.exe",
            "iworldpc.exe",
            "MicroMiniNew.exe",
            "microminiforwebbrowser.exe",
        ];

        /// <summary>The game's install folder: %APPDATA%\miniworldOverseasgame.</summary>
        public static string Dir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "miniworldOverseasgame");

        /// <summary>The file where the official launcher keeps a copy of the device ID.</summary>
        public static string DeviceProfile => Path.Combine(Dir, "achive_profile");

        /// <summary>
        /// Every per-account player-data folder the game uses: %APPDATA%\miniworddata* (410, 999, 110, and ANY
        /// other id). Found by enumeration, not a fixed list, so a folder for an id we have not seen is watched
        /// and swept too. (Only folders the game actually loads at runtime, i.e. under %APPDATA%; a manual copy
        /// elsewhere such as F:\miniworddata410 is not loaded by the game, so it needs no live watching.)
        /// </summary>
        public static IReadOnlyList<string> DataFolders()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            try { return [.. Directory.EnumerateDirectories(appData, "miniworddata*")]; }
            catch { return []; }
        }

        /// <summary>The game's own executables that exist in its folder, as full paths.</summary>
        public static string[] FindExecutables(string gameDir) =>
            ExecutableNames.Select(name => Path.Combine(gameDir, name)).Where(File.Exists).ToArray();

        /// <summary>True when the path names one of the game's own executables, wherever it is.</summary>
        public static bool IsGameExecutable(string? path) =>
            !string.IsNullOrEmpty(path) && ExecutableNames.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Names (without .exe) of game processes currently running. When the launcher has just opened and sees
        /// the game already running, the game was started OUTSIDE the launcher and so has none of its protection.
        /// </summary>
        public static List<string> RunningProcessNames()
        {
            var found = new List<string>();
            foreach (string exe in ExecutableNames)
            {
                string stem = Path.GetFileNameWithoutExtension(exe);
                try
                {
                    if (Process.GetProcessesByName(stem).Length > 0 && !found.Contains(stem)) found.Add(stem);
                }
                catch { /* a process may exit mid-enumeration — ignore */ }
            }
            return found;
        }
    }
}
