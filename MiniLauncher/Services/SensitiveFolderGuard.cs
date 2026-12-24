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

        /// <summary>Add a No-Read-Up label to each sensitive folder so the Low game cannot read it.</summary>
        public static List<string> Block(bool includeDocuments, Action<string> log)
        {
            var done = new List<string>();
            foreach (string dir in SensitiveFolders(includeDocuments))
            {
                int code = IntegrityLabeler.Set(dir, "(OI)(CI)(NR)M", log);
                if (code < 0) continue;
                done.Add(dir);
                log(code == 0 ? $"read-block: Low game can no longer read {dir}"
                              : $"read-block: labelled {dir} (icacls exit {code} — some files were skipped)");
                Record(done, log);
            }
            return done;
        }

        /// <summary>Remove the No-Read-Up label from every recorded folder (restore normal readability).</summary>
        public static void Restore(Action<string> log)
        {
            string[] dirs;
            try { dirs = File.Exists(RecordPath) ? File.ReadAllLines(RecordPath) : []; }
            catch { return; }
            foreach (string dir in dirs)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                // Re-label Medium with the default policy (no NR) — restores read access for lower-integrity apps.
                if (IntegrityLabeler.Set(dir, "(OI)(CI)M", log) == 0) log($"read-block: restored read access to {dir}");
            }
            try { if (File.Exists(RecordPath)) File.Delete(RecordPath); } catch { /* best-effort */ }
        }

        /// <summary>True if any sensitive folder is currently read-blocked.</summary>
        public static bool HasBlocks()
        {
            try { return File.Exists(RecordPath) && File.ReadAllLines(RecordPath).Any(l => l.Trim().Length > 0); }
            catch { return false; }
        }

        private static void Record(IEnumerable<string> done, Action<string> log)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RecordPath)!);
                var existing = File.Exists(RecordPath) ? File.ReadAllLines(RecordPath) : [];
                File.WriteAllLines(RecordPath, existing.Union(done, StringComparer.OrdinalIgnoreCase));
            }
            catch (Exception ex) { log($"read-block: could not write the undo record: {ex.Message}"); }
        }
    }
}
