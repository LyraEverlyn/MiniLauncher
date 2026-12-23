using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// The single sink for guard-log lines. Everything the launcher writes goes here, so the live log
    /// window (which tails this file) shows it, whichever part of the launcher produced it.
    /// </summary>
    public static class Diagnostics
    {
        public static readonly string GuardLogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiniLauncher", "guard.log");

        public static void Log(string message)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(GuardLogPath)!);
                File.AppendAllText(GuardLogPath,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
