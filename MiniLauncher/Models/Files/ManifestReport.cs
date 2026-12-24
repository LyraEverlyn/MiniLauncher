namespace MiniLauncher.Models
{
    /// <summary>What verifying the game folder against the manifest found.</summary>
    public sealed record ManifestReport(
        List<string> Modified, List<string> Missing, List<string> UnexpectedExecutables, int Checked)
    {
        public bool Clean => Modified.Count == 0 && Missing.Count == 0 && UnexpectedExecutables.Count == 0;
    }
}
