using System.IO;
using Microsoft.Win32;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Reads and writes the saved device ID. The official launcher (MicroMiniNew.exe) uses the registry value and
    /// copies it to achive_profile; with neither there it works the ID out from the hardware again and saves it.
    /// A game started by this launcher uses neither: it gets a random ID on its command line (see GameLaunch).
    /// </summary>
    public sealed class DeviceIdStore(string registryKey, string profilePath)
    {
        private const string ValueName = "deviceidd";

        public static DeviceIdStore ForGame() => new(@"Software\SysDevice_Miniw", GameInstall.DeviceProfile);

        public DeviceIdState Read()
        {
            using var key = Registry.CurrentUser.OpenSubKey(registryKey);
            return new(key?.GetValue(ValueName) as string, File.Exists(profilePath) ? File.ReadAllText(profilePath) : null);
        }

        /// <summary>Writes both places, or puts both back as they were and throws.</summary>
        public void Write(DeviceIdState state)
        {
            var before = Read();
            try
            {
                WriteProfile(state.Profile); // first, as the more likely one to fail
                WriteRegistry(state.Registry);
            }
            catch
            {
                try { WriteProfile(before.Profile); } catch (Exception ex) when (IsAccessProblem(ex)) { }
                try { WriteRegistry(before.Registry); } catch (Exception ex) when (IsAccessProblem(ex)) { }
                throw;
            }
        }

        internal static bool IsAccessProblem(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

        private void WriteRegistry(string? value)
        {
            if (value == null)
            {
                using var existing = Registry.CurrentUser.OpenSubKey(registryKey, writable: true);
                existing?.DeleteValue(ValueName, throwOnMissingValue: false);
                return;
            }
            using var key = Registry.CurrentUser.CreateSubKey(registryKey);
            key.SetValue(ValueName, value, RegistryValueKind.String);
        }

        // Written in place, so the file keeps the label that lets the Low-integrity game write to it.
        private void WriteProfile(string? content)
        {
            if (content != null) File.WriteAllText(profilePath, content);
            else if (File.Exists(profilePath)) File.Delete(profilePath);
        }
    }
}
