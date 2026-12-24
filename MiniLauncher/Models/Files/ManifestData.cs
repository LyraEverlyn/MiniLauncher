using System.Text.Json.Serialization;

namespace MiniLauncher.Models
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
}
