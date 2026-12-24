using System.Diagnostics;
using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// When the game runs at Low integrity it can only write to folders labelled Low. Its install folder and the
    /// per-account miniworddata* folders must stay writable, so this labels exactly those folders (and their
    /// contents) Low before launch, and records which folders it changed so the change can be undone — a Low
    /// label is a real change to the user's files, so it is never silent and always reversible.
    ///
    /// Uses icacls (run by the elevated launcher, before the game starts — not a child of the game, so the guard
    /// does not see it). Best-effort and bounded: /C continues past per-file errors, so one locked file does not
    /// stop the rest.
    /// </summary>
    public static class GameFolderIntegrity
    {
        public static readonly string RecordPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MiniLauncher", "integrity_labeled.txt");

        /// <summary>Label each existing folder (and its contents) Low. Records the folders for later restore.</summary>
        public static List<string> LabelLow(IEnumerable<string> dirs, Action<string> log)
        {
            var done = new List<string>();
            foreach (string dir in dirs)
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                if (SetLevel(dir, "L", log)) { done.Add(dir); log($"integrity: labelled Low {dir}"); }
            }
            if (done.Count > 0)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(RecordPath)!);
                    var existing = File.Exists(RecordPath) ? File.ReadAllLines(RecordPath) : [];
                    File.WriteAllLines(RecordPath, existing.Union(done, StringComparer.OrdinalIgnoreCase));
                }
                catch (Exception ex) { log($"integrity: could not write the undo record: {ex.Message}"); }
            }
            return done;
        }

        /// <summary>Restore every recorded folder to the default (Medium) label and clear the record.</summary>
        public static void Restore(Action<string> log)
        {
            string[] dirs;
            try { dirs = File.Exists(RecordPath) ? File.ReadAllLines(RecordPath) : []; }
            catch { return; }
            foreach (string dir in dirs)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                if (SetLevel(dir, "M", log)) log($"integrity: restored Medium {dir}");
            }
            try { if (File.Exists(RecordPath)) File.Delete(RecordPath); } catch { /* best-effort */ }
        }

        /// <summary>True if any folder is currently recorded as Low-labelled.</summary>
        public static bool HasLabels()
        {
            try { return File.Exists(RecordPath) && File.ReadAllLines(RecordPath).Any(l => l.Trim().Length > 0); }
            catch { return false; }
        }

        private static bool SetLevel(string dir, string level, Action<string> log)
        {
            try
            {
                // (OI)(CI) so new children inherit; /T applies to existing children; /C /Q keep it quiet and
                // tolerant of locked files.
                var psi = new ProcessStartInfo("icacls",
                    $"\"{dir}\" /setintegritylevel (OI)(CI){level} /T /C /Q")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var p = Process.Start(psi);
                if (p == null) return false;
                p.WaitForExit();
                return p.ExitCode == 0;
            }
            catch (Exception ex)
            {
                log($"integrity: icacls failed for {dir}: {ex.Message}");
                return false;
            }
        }
    }
}
