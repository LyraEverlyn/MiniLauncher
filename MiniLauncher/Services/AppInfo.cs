using System.Reflection;

namespace MiniLauncher.Services
{
    /// <summary>
    /// The launcher's own version, read from the assembly. The Windows "installed apps" list shows the INSTALLER's
    /// display version (stuck at 1.1.0, since builds ship by replacing the exe, not re-running the installer), so
    /// it cannot tell you which build is actually running — this can, and it is shown in the UI and logged at
    /// session start.
    /// </summary>
    public static class AppInfo
    {
        /// <summary>The three-part version, e.g. "1.4.17".</summary>
        public static string Version { get; } = Compute();

        private static string Compute()
        {
            var asm = Assembly.GetExecutingAssembly();
            string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrEmpty(info))
            {
                int plus = info.IndexOf('+'); // strip the git hash the SDK appends ("1.4.17+abcdef…")
                return (plus > 0 ? info[..plus] : info).Trim();
            }
            return asm.GetName().Version?.ToString(3) ?? "?";
        }
    }
}
