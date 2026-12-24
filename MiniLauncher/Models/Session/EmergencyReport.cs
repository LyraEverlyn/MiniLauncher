namespace MiniLauncher.Models
{
    /// <summary>
    /// The result of one emergency run: what was collected before cleanup, what cleanup did, and a plain-language
    /// summary for the player.
    /// </summary>
    public sealed class EmergencyReport
    {
        public string Reason = "";
        public DateTime At;
        public string EvidenceDir = "";
        public IReadOnlyList<string> RecentLog = [];
        public IReadOnlyList<string> Processes = [];
        public IReadOnlyList<string> Connections = [];
        public IReadOnlyList<string> ChangedFiles = [];
        public IReadOnlyList<string> Quarantined = [];
        public bool NetworkCut;
        public bool GameClosed;
        public readonly List<string> Problems = [];
        public string Summary = "";
    }
}
