using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiniLauncher.Services
{
    /// <summary>One file's fingerprint in the manifest.</summary>
    public sealed record ManifestEntry(string Sha256, long Size);

    /// <summary>
    /// A baseline of the game's files, captured from a clean install, so a later launch can tell whether
    /// any immutable file (an asset, an original .dll, the game exe) was changed, replaced or removed.
    /// </summary>
    public sealed class ManifestData
    {
        [JsonPropertyName("createdUtc")] public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        /// <summary>Glob-ish patterns for files the game rewrites itself; these are not hashed or verified.</summary>
        [JsonPropertyName("mutable")] public List<string> Mutable { get; set; } = new(DefaultMutable);
        [JsonPropertyName("files")] public Dictionary<string, ManifestEntry> Files { get; set; } = new();

        public static readonly string[] DefaultMutable =
        [
            "*.log", "*.tmp", "*.temp", "*.dmp", "*.etl", "*.lock", "*.bak", "*.old",
            "cache/", "caches/", "temp/", "tmp/", "logs/", "log/", "userdefault/",
            "crashdump/", "crash/", "dump/", "dumps/", "download/", "downloads/",
            "gameapp.log",
            // The game and its embedded browser (CEF) write these themselves at runtime, so they are
            // noise in the check rather than a sign of tampering.
            "gpucache/", "blob_storage/", "code cache/",
            "microlanucherlog.txt", "microbrowserlog.txt", "microbrowserrenderprocesslog.txt",
        ];
    }

    /// <summary>What verifying the game folder against the manifest found.</summary>
    public sealed record ManifestReport(
        List<string> Modified, List<string> Missing, List<string> UnexpectedExecutables, int Checked)
    {
        public bool Clean => Modified.Count == 0 && Missing.Count == 0 && UnexpectedExecutables.Count == 0;
    }

    public static class GameManifest
    {
        public static readonly string DefaultPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MiniLauncher", "game_manifest.json");

        private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".com", ".scr", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse",
            ".wsf", ".wsh", ".msi", ".msp", ".hta", ".cpl", ".jar", ".pif", ".sys", ".drv",
        };

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        };

        /// <summary>Hashes every immutable file under the game folder and writes the baseline manifest.</summary>
        public static int Generate(string gameDir, string? outPath = null)
        {
            gameDir = Path.GetFullPath(gameDir);
            var data = new ManifestData();
            foreach (string full in Directory.EnumerateFiles(gameDir, "*", SearchOption.AllDirectories))
            {
                string rel = Normalize(Path.GetRelativePath(gameDir, full));
                if (IsMutable(rel, data.Mutable)) continue;
                try
                {
                    var info = new FileInfo(full);
                    data.Files[rel] = new ManifestEntry(HashFile(full), info.Length);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            outPath ??= DefaultPath;
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllText(outPath, JsonSerializer.Serialize(data, JsonOptions));
            return data.Files.Count;
        }

        public static ManifestData? Load(string? path = null)
        {
            path ??= DefaultPath;
            if (!File.Exists(path)) return null;
            try { return JsonSerializer.Deserialize<ManifestData>(File.ReadAllText(path), JsonOptions); }
            catch (JsonException) { return null; }
        }

        /// <summary>
        /// Compares the game folder against the manifest. Reports immutable files whose content changed
        /// (Modified), files in the manifest that are now gone (Missing), and executable/script files that
        /// appeared and are not in the manifest (UnexpectedExecutables). A game update legitimately changes
        /// many files, so the caller should offer to re-baseline rather than treat a report as proof of attack.
        /// </summary>
        public static ManifestReport Verify(string gameDir, ManifestData manifest)
        {
            gameDir = Path.GetFullPath(gameDir);
            var modified = new List<string>();
            var missing = new List<string>();
            var unexpected = new List<string>();
            int checkedCount = 0;

            var onDisk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string full in Directory.EnumerateFiles(gameDir, "*", SearchOption.AllDirectories))
            {
                string rel = Normalize(Path.GetRelativePath(gameDir, full));
                onDisk.Add(rel);
                if (IsMutable(rel, manifest.Mutable)) continue;

                if (manifest.Files.TryGetValue(rel, out var entry))
                {
                    checkedCount++;
                    try
                    {
                        var info = new FileInfo(full);
                        // Fast path: a size change is already a change; only hash when the size still matches.
                        if (info.Length != entry.Size || HashFile(full) != entry.Sha256)
                            modified.Add(rel);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                else if (ExecutableExtensions.Contains(Path.GetExtension(rel)))
                {
                    unexpected.Add(rel); // a new program/library not in the trusted baseline
                }
            }

            foreach (string rel in manifest.Files.Keys)
                if (!onDisk.Contains(rel)) missing.Add(rel);

            return new ManifestReport(modified, missing, unexpected, checkedCount);
        }

        // pattern "name/" = a directory segment anywhere; "*.ext" = extension; otherwise a file name or rel path.
        internal static bool IsMutable(string relPath, IEnumerable<string> patterns)
        {
            string lower = relPath.ToLowerInvariant();
            string[] segments = lower.Split('/');
            string ext = Path.GetExtension(lower);
            string name = segments[^1];

            foreach (string raw in patterns)
            {
                string p = raw.ToLowerInvariant();
                if (p.EndsWith('/'))
                {
                    string dir = p[..^1];
                    if (segments[..^1].Contains(dir)) return true;
                }
                else if (p.StartsWith("*."))
                {
                    if (ext == p[1..]) return true;
                }
                else if (name == p || lower == p) return true;
            }
            return false;
        }

        private static string Normalize(string rel) => rel.Replace('\\', '/');

        private static string HashFile(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
        }
    }
}
