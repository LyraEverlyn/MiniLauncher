using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Moves a flagged file out of the folder it was dropped into, into a quarantine folder under the
    /// launcher's own data, so it is no longer where the game (or a later launch) would read or run it.
    /// The file is kept, not deleted, so it can still be inspected. The quarantine folder is on the same
    /// volume as the game's AppData folders, so the move is a rename and does not copy the bytes.
    /// </summary>
    public static class Quarantine
    {
        public static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MiniLauncher", "quarantine");

        /// <summary>
        /// Moves <paramref name="path"/> into the quarantine folder. Returns the new path, or null if the
        /// file could not be moved (e.g. it was already gone or stayed locked).
        /// </summary>
        public static string? Isolate(string path, Action<string> log)
        {
            try
            {
                if (!File.Exists(path)) return null;
                Directory.CreateDirectory(Dir);

                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
                // Keep the original name (for review) but prefix a timestamp so repeats don't collide, and
                // add a .quarantine suffix so a double-click won't run it by accident.
                string dest = Path.Combine(Dir, $"{stamp}__{Path.GetFileName(path)}.quarantine");

                for (int attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        File.Move(path, dest, overwrite: true);
                        log($"QUARANTINED {path} -> {dest}");
                        return dest;
                    }
                    catch (IOException) { Thread.Sleep(120); } // briefly locked — retry
                }

                // Last resort: copy then delete, in case Move keeps failing across a boundary.
                File.Copy(path, dest, overwrite: true);
                File.Delete(path);
                log($"QUARANTINED {path} -> {dest}");
                return dest;
            }
            catch (Exception ex)
            {
                log($"Could not quarantine {path}: {ex.Message}");
                return null;
            }
        }
    }
}
