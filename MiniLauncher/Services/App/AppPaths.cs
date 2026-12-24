using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>Where the launcher keeps its own files: %LOCALAPPDATA%\MiniLauncher.</summary>
    public static class AppPaths
    {
        public static readonly string Data = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiniLauncher");

        public static string InData(string name) => Path.Combine(Data, name);
    }
}
