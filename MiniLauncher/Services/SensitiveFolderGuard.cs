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
                // The root label is inherited by children, but a child that carries its OWN explicit label would
                // NOT inherit it and would stay readable. So label the actual secret files/stores explicitly too,
                // and verify THOSE — not just the folder root — before claiming the folder is protected.
                var probes = SecretProbes(dir);
                uint err = MandatoryLabel.SetNoReadUp(dir);
                foreach (string probe in probes) MandatoryLabel.SetNoReadUp(probe);

                if (err != 0 || !MandatoryLabel.HasNoReadUp(dir) || !probes.All(MandatoryLabel.HasNoReadUp))
                {
                    // Verification failed. Clear anything we DID manage to label, so no half-applied label is left
                    // on disk that the tray (which only knows recorded folders) could never undo.
                    MandatoryLabel.Clear(dir);
                    foreach (string probe in probes) MandatoryLabel.Clear(probe);
                    log($"read-block FAILED for {dir} (error {err}; label did not read back) — NOT protected, reverted");
                    continue;
                }
                done.Add(dir);
                log($"read-block: Low game can no longer read {dir} ({probes.Count} secret file(s) verified)");
                WriteRecord(Union(ReadRecord(), done), log);
            }
            return done;
        }

        /// <summary>
        /// The specific credential/token files or stores inside a sensitive folder — the things that actually hold
        /// secrets. Labelling and verifying these (not only the folder root) guards against a child that has its
        /// own explicit label and would otherwise not inherit the block. Only existing paths are returned.
        /// </summary>
        public static List<string> SecretProbes(string folder)
        {
            var probes = new List<string>();
            string name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar));

            bool isChromiumUserData = folder.EndsWith("User Data", StringComparison.OrdinalIgnoreCase)
                                       || name.StartsWith("Opera", StringComparison.OrdinalIgnoreCase);
            if (isChromiumUserData)
            {
                probes.Add(Path.Combine(folder, "Local State"));
                // Each browser profile (Default, Profile 1, Guest Profile, …) has its own secret files.
                IEnumerable<string> profileDirs;
                try
                {
                    profileDirs = Directory.EnumerateDirectories(folder)
                        .Where(d => { string n = Path.GetFileName(d);
                                      return n.Equals("Default", StringComparison.OrdinalIgnoreCase)
                                          || n.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase)
                                          || n.Equals("Guest Profile", StringComparison.OrdinalIgnoreCase); });
                }
                catch { profileDirs = []; }
                // Opera keeps its profile files at the folder root, not under a Default subfolder.
                foreach (string p in profileDirs.Append(folder))
                {
                    probes.Add(Path.Combine(p, "Login Data"));
                    probes.Add(Path.Combine(p, "Cookies"));
                    probes.Add(Path.Combine(p, "Web Data"));
                    probes.Add(Path.Combine(p, "Network", "Cookies"));
                }
            }
            else if (name.Equals("Profiles", StringComparison.OrdinalIgnoreCase)) // Firefox
            {
                IEnumerable<string> ffProfiles;
                try { ffProfiles = Directory.EnumerateDirectories(folder); } catch { ffProfiles = []; }
                foreach (string p in ffProfiles)
                {
                    probes.Add(Path.Combine(p, "logins.json"));
                    probes.Add(Path.Combine(p, "key4.db"));
                    probes.Add(Path.Combine(p, "cookies.sqlite"));
                }
            }
            else if (name.StartsWith("discord", StringComparison.OrdinalIgnoreCase))
            {
                probes.Add(Path.Combine(folder, "Local Storage", "leveldb")); // Discord token store
                probes.Add(Path.Combine(folder, "sessionStorage"));
            }

            return probes.Where(p => File.Exists(p) || Directory.Exists(p))
                         .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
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
                // Clear the explicit labels we put on the secret files too (the root clear does not touch a child
                // that carries its own explicit label).
                var probes = SecretProbes(dir);
                foreach (string probe in probes) MandatoryLabel.Clear(probe);

                if (err == 0 && !MandatoryLabel.HasNoReadUp(dir) && !probes.Any(MandatoryLabel.HasNoReadUp))
                    log($"read-block: restored read access to {dir}");
                else
                {
                    stillBlocked.Add(dir);
                    log($"read-block: could NOT fully restore {dir} (error {err}) — still blocked");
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
