using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Low integrity stops the game WRITING outside its own folders, but by default a Low process can still READ
    /// higher-integrity files. An account-stealer that gets into the game could therefore read saved browser
    /// passwords/cookies and Discord tokens. This adds a No-Read-Up (NR) mandatory label at Medium to those
    /// sensitive folders: a Low subject (the de-elevated game) can no longer read them, while the user's own
    /// Medium/High apps (the browser itself, Discord) still can.
    ///
    /// Opt-in and fully reversible: Block records every folder it changes, and Restore removes the NR policy
    /// (re-labels the folder Medium with the default policy). It depends on the game running at Low integrity —
    /// NR only blocks subjects BELOW Medium, so if the game is run at Medium this protection does nothing.
    /// </summary>
    public static class SensitiveFolderGuard
    {
        public static readonly string RecordPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MiniLauncher", "readblock_labeled.txt");

        /// <summary>Folders holding saved credentials/tokens that the game never legitimately needs to read.</summary>
        public static List<string> SensitiveFolders(bool includeDocuments)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var candidates = new List<string>
            {
                // Chromium-family browser profiles (Login Data, Cookies, Local State hold the secrets).
                Path.Combine(local, "Google", "Chrome", "User Data"),
                Path.Combine(local, "Microsoft", "Edge", "User Data"),
                Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"),
                Path.Combine(local, "CocCoc", "Browser", "User Data"),
                Path.Combine(local, "Chromium", "User Data"),
                Path.Combine(roaming, "Opera Software", "Opera Stable"),
                Path.Combine(roaming, "Opera Software", "Opera GX Stable"),
                // Firefox profiles.
                Path.Combine(roaming, "Mozilla", "Firefox", "Profiles"),
                // Discord token store.
                Path.Combine(roaming, "discord"),
                Path.Combine(roaming, "discordptb"),
                Path.Combine(roaming, "discordcanary"),
            };
            if (includeDocuments)
                candidates.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));

            return candidates.Where(d => !string.IsNullOrEmpty(d) && Directory.Exists(d))
                             .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// Add a verified No-Read-Up label to each sensitive folder so the Low game cannot read it. A folder is
        /// only recorded (and only counted as protected) when the native call returns success AND the label reads
        /// back as present — a failure is never reported as a block.
        /// </summary>
        public static List<string> Block(bool includeDocuments, Action<string> log)
        {
            var done = new List<string>();
            foreach (string dir in SensitiveFolders(includeDocuments))
            {
                uint err = MandatoryLabel.SetNoReadUp(dir);
                if (err != 0)
                {
                    log($"read-block FAILED for {dir} (error {err}) — NOT protected");
                    continue;
                }
                if (!MandatoryLabel.HasNoReadUp(dir))
                {
                    log($"read-block FAILED for {dir} (label did not read back) — NOT protected");
                    continue;
                }
                done.Add(dir);
                log($"read-block: Low game can no longer read {dir} (verified)");
                WriteRecord(Union(ReadRecord(), done), log);
            }
            return done;
        }

        /// <summary>
        /// Remove the No-Read-Up label from every recorded folder (restore normal readability). Folders that fail
        /// to restore are KEPT in the record (still blocked) so the user is not told they are clear when they are
        /// not; the record is deleted only when every folder was restored.
        /// </summary>
        public static void Restore(Action<string> log)
        {
            string[] dirs = ReadRecord();
            var stillBlocked = new List<string>();
            foreach (string dir in dirs)
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                if (!Directory.Exists(dir)) continue; // gone — nothing to restore, drop from record
                uint err = MandatoryLabel.Clear(dir);
                if (err == 0 && !MandatoryLabel.HasNoReadUp(dir))
                    log($"read-block: restored read access to {dir}");
                else
                {
                    stillBlocked.Add(dir);
                    log($"read-block: could NOT restore {dir} (error {err}) — still blocked");
                }
            }
            if (stillBlocked.Count > 0) WriteRecord(stillBlocked, log);
            else { try { if (File.Exists(RecordPath)) File.Delete(RecordPath); } catch { /* best-effort */ } }
        }

        /// <summary>True if any sensitive folder is currently read-blocked.</summary>
        public static bool HasBlocks()
        {
            try { return File.Exists(RecordPath) && File.ReadAllLines(RecordPath).Any(l => l.Trim().Length > 0); }
            catch { return false; }
        }

        private static string[] ReadRecord()
        {
            try { return File.Exists(RecordPath) ? File.ReadAllLines(RecordPath) : []; }
            catch { return []; }
        }

        private static IEnumerable<string> Union(IEnumerable<string> a, IEnumerable<string> b)
            => a.Union(b, StringComparer.OrdinalIgnoreCase);

        private static void WriteRecord(IEnumerable<string> dirs, Action<string> log)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RecordPath)!);
                File.WriteAllLines(RecordPath, dirs.Where(d => !string.IsNullOrWhiteSpace(d))
                                                   .Distinct(StringComparer.OrdinalIgnoreCase));
            }
            catch (Exception ex) { log($"read-block: could not write the undo record: {ex.Message}"); }
        }
    }
}
