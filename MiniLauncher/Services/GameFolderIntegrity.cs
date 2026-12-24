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
                int code = SetLevel(dir, "L", log);
                if (code < 0) continue; // icacls never ran — nothing was changed, so do not record it
                // Record a folder that was attempted even if icacls returned non-zero: with /C a single locked
                // file makes it exit non-zero although the folder is mostly labelled, and we must still be able
                // to undo it. Record incrementally so a crash mid-run keeps the progress already made.
                done.Add(dir);
                log(code == 0 ? $"integrity: labelled Low {dir}"
                              : $"integrity: labelled Low {dir} (icacls exit {code} — some files were skipped)");
                Record(done, log);
            }
            return done;
        }

        private static void Record(IEnumerable<string> done, Action<string> log)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RecordPath)!);
                var existing = File.Exists(RecordPath) ? File.ReadAllLines(RecordPath) : [];
                File.WriteAllLines(RecordPath, existing.Union(done, StringComparer.OrdinalIgnoreCase));
            }
            catch (Exception ex) { log($"integrity: could not write the undo record: {ex.Message}"); }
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
                if (SetLevel(dir, "M", log) == 0) log($"integrity: restored Medium {dir}");
            }
            try { if (File.Exists(RecordPath)) File.Delete(RecordPath); } catch { /* best-effort */ }
        }

        /// <summary>True if any folder is currently recorded as Low-labelled.</summary>
        public static bool HasLabels()
        {
            try { return File.Exists(RecordPath) && File.ReadAllLines(RecordPath).Any(l => l.Trim().Length > 0); }
            catch { return false; }
        }

        /// <summary>
        /// Runs icacls to set the integrity level of a folder tree. Returns the process exit code, or -1 if the
        /// process could not even be started. The caller decides what a non-zero code means (with /C it can be
        /// non-zero while the folder is mostly labelled).
        /// NOTE: this blocks until icacls exits and can take minutes on a large tree — call it off the UI thread.
        /// </summary>
        private static int SetLevel(string dir, string level, Action<string> log)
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
                if (p == null) return -1;
                // Drain both pipes concurrently BEFORE WaitForExit: icacls can print a line per skipped file and
                // a full pipe buffer would otherwise deadlock (it blocks writing, we block waiting).
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                p.WaitForExit();
                string err = stderr.GetAwaiter().GetResult();
                _ = stdout.GetAwaiter().GetResult();
                if (p.ExitCode != 0 && !string.IsNullOrWhiteSpace(err))
                    log($"integrity: icacls notes for {dir}: {err.Trim().Split('\n').LastOrDefault()?.Trim()}");
                return p.ExitCode;
            }
            catch (Exception ex)
            {
                log($"integrity: icacls failed for {dir}: {ex.Message}");
                return -1;
            }
        }
    }
}
