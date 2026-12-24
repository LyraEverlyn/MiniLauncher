using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace MiniLauncher.Services
{
    /// <summary>
    /// The log, split by subject into alerts.log, network.log and launcher.log. When a file is full it becomes
    /// "*.old.log", replacing the one before it. Safe to use from any thread.
    /// </summary>
    public sealed partial class LogFiles(string folder, long maxBytes = 2 * 1024 * 1024)
    {
        private const string TimeFormat = "yyyy-MM-dd HH:mm:ss.fff";
        private const int TailBytes = 256 * 1024;
        private static readonly string[] Names = ["launcher", "network", "alerts"];

        private readonly Lock _lock = new();

        public string Folder => folder;

        /// <summary>The file that lines of this kind go to.</summary>
        public string PathOf(LogKind kind) => PathOf(NameOf(kind));

        public void Write(LogKind kind, string message)
        {
            string tag = kind switch { LogKind.Attack => "[ATTACK] ", LogKind.Warning => "[WARNING] ", _ => "" };
            lock (_lock) Append(NameOf(kind), $"{Now()} {tag}{message}");
        }

        /// <summary>Marks the launcher being opened, in every file, so each can be read by itself.</summary>
        public void StartSession(string version)
        {
            lock (_lock)
            {
                string line = $"{Now()} === MiniLauncher v{version} opened ===";
                foreach (string name in Names) Append(name, line);
            }
        }

        /// <summary>The most recent lines of all files together, oldest first.</summary>
        public IReadOnlyList<LogEntry> Read()
        {
            var entries = Names.SelectMany(ReadFile).OrderBy(e => e.Time).ToList(); // a stable sort
            var seen = new HashSet<LogEntry>();
            entries.RemoveAll(e => e.IsSession && !seen.Add(e with { Kind = LogKind.Protection }));
            return entries;
        }

        /// <summary>The last lines as text, for the evidence of an emergency.</summary>
        public IReadOnlyList<string> Tail(int count) =>
            [.. Read().TakeLast(count).Select(e => $"{e.Time.ToString(TimeFormat, CultureInfo.InvariantCulture)} {e.Text}")];

        /// <summary>Changes whenever something was written; cheap enough to poll.</summary>
        public string Fingerprint() => string.Join('|', Names.Select(n =>
        {
            var file = new FileInfo(PathOf(n));
            return file.Exists ? $"{file.Length} {file.LastWriteTimeUtc.Ticks}" : "";
        }));

        private static string NameOf(LogKind kind) => kind switch
        {
            LogKind.Attack or LogKind.Warning => "alerts",
            LogKind.Network => "network",
            _ => "launcher",
        };

        private string PathOf(string name) => Path.Combine(folder, name + ".log");
        private string OldPathOf(string name) => Path.Combine(folder, name + ".old.log");
        private static string Now() => DateTime.Now.ToString(TimeFormat, CultureInfo.InvariantCulture);

        private void Append(string name, string line)
        {
            try
            {
                Directory.CreateDirectory(folder);
                var file = new FileInfo(PathOf(name));
                if (file.Exists && file.Length >= maxBytes)
                {
                    // A full file that cannot be moved now (open elsewhere) just keeps growing until it can.
                    try { file.MoveTo(OldPathOf(name), overwrite: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                File.AppendAllText(PathOf(name), line + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private List<LogEntry> ReadFile(string name)
        {
            string text = ReadTail(PathOf(name));
            if (text.Length < TailBytes / 2) text = ReadTail(OldPathOf(name)) + text; // just started a new file

            var entries = new List<LogEntry>();
            foreach (string line in text.Split('\n'))
            {
                string content = line.TrimEnd('\r');
                if (LinePattern().Match(content) is { Success: true } m && DateTime.TryParseExact(m.Groups["time"].Value,
                        TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                {
                    var kind = m.Groups["tag"].Value switch
                    {
                        "ATTACK" => LogKind.Attack,
                        "WARNING" => LogKind.Warning,
                        _ => name == "network" ? LogKind.Network : LogKind.Protection,
                    };
                    string message = m.Groups["text"].Value;
                    entries.Add(SessionPattern().Match(message) is { Success: true } s
                        ? new(time, LogKind.Protection, message, s.Groups[1].Value) : new(time, kind, message));
                }
                else if (content.Length > 0 && entries.Count > 0) // the rest of a message with a line break
                    entries[^1] = entries[^1] with { Text = entries[^1].Text + "\n" + content };
            }
            return entries;
        }

        // The end of the file, from the start of a line.
        private static string ReadTail(string path)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                bool cut = file.Length > TailBytes;
                if (cut) file.Seek(-TailBytes, SeekOrigin.End);
                using var reader = new StreamReader(file, Encoding.UTF8);
                if (cut) reader.ReadLine();
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
        }

        [GeneratedRegex(@"^(?<time>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}) (\[(?<tag>ATTACK|WARNING)\] )?(?<text>.*)$")]
        private static partial Regex LinePattern();

        [GeneratedRegex(@"^=== MiniLauncher v(\S+) opened ===$")]
        private static partial Regex SessionPattern();
    }
}
