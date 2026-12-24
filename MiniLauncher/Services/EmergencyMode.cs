using System.Text;

namespace MiniLauncher.Services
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

    /// <summary>
    /// The "panic button". One call that, in order: snapshots the evidence FIRST (recent log, running processes,
    /// live connections, files changed this session), then cuts the game's network, closes the game, and
    /// quarantines any unknown auto-run file — ending with a plain-language summary. Evidence is always taken
    /// before anything is cleaned, so the trail survives. Every dependency is injected so the orchestration
    /// (order, report, summary) is unit-testable without Windows; the launcher supplies the real collectors and
    /// actions. A watchdog can call this automatically on a clear attack sign, exactly as the button does.
    /// </summary>
    public static class EmergencyMode
    {
        public sealed class Deps
        {
            public required Func<IReadOnlyList<string>> RecentLog;
            public required Func<IReadOnlyList<string>> Processes;
            public required Func<IReadOnlyList<string>> Connections;
            public required Func<IReadOnlyList<string>> ChangedFiles;
            public required Func<string> MakeEvidenceDir;             // create + return the evidence folder
            public required Action<string, string> WriteEvidenceFile; // (file name, contents)
            public required Action CutNetwork;
            public required Action CloseGame;
            public required Func<IReadOnlyList<string>> QuarantineAutoRun;
            public required Action<string> Log;
        }

        public static EmergencyReport Trigger(string reason, Deps d)
        {
            var r = new EmergencyReport { Reason = reason, At = DateTime.Now };
            d.Log($"EMERGENCY triggered: {reason}");

            r.EvidenceDir = Try(d.MakeEvidenceDir, "", r, "create evidence folder") ?? "";

            // 1. The live, time-sensitive evidence FIRST — the connections (the exfil channel) and the process
            //    list — captured while the game is still up, before anything is cut or closed. These are quick.
            r.Connections = Try(d.Connections, [], r, "list live connections")!;
            r.Processes = Try(d.Processes, [], r, "list running processes")!;

            // 2. Cut the game's network immediately (reversible, scoped to the game) so any exfil stops now,
            //    rather than only once the game is closed a few seconds later.
            if (RunStep(d.CutNetwork, r, "cut the game's network")) { r.NetworkCut = true; d.Log("EMERGENCY: game network cut"); }

            // 3. The slower evidence — walking the game/data folders for changed files, and the log tail — after
            //    the network is already cut.
            r.ChangedFiles = Try(d.ChangedFiles, [], r, "find changed files")!;
            r.RecentLog = Try(d.RecentLog, [], r, "read recent log")!;

            SafeWrite(d, "connections.txt", r.Connections, r);
            SafeWrite(d, "processes.txt", r.Processes, r);
            SafeWrite(d, "changed-files.txt", r.ChangedFiles, r);
            SafeWrite(d, "recent-log.txt", r.RecentLog, r);

            // 4. Close the game and its processes.
            if (RunStep(d.CloseGame, r, "close the game")) { r.GameClosed = true; d.Log("EMERGENCY: game closed"); }

            // 5. Quarantine any unknown auto-run file left behind.
            r.Quarantined = Try(d.QuarantineAutoRun, [], r, "quarantine auto-run files")!;
            if (r.Quarantined.Count > 0) d.Log($"EMERGENCY: quarantined {r.Quarantined.Count} auto-run file(s)");

            r.Summary = BuildSummary(r);
            SafeWrite(d, "report.txt", SummaryHeader(r).Concat(r.Summary.Split('\n')).ToList(), r);
            d.Log($"EMERGENCY done: {r.Quarantined.Count} quarantined, {r.ChangedFiles.Count} changed files, " +
                  $"{r.Problems.Count} step error(s). Evidence: {r.EvidenceDir}");
            return r;
        }

        private static T? Try<T>(Func<T> f, T fallback, EmergencyReport r, string what)
        {
            try { return f(); }
            catch (Exception ex) { r.Problems.Add($"Could not {what}: {ex.Message}"); return fallback; }
        }

        private static bool RunStep(Action a, EmergencyReport r, string what)
        {
            try { a(); return true; }
            catch (Exception ex) { r.Problems.Add($"Could not {what}: {ex.Message}"); return false; }
        }

        private static void SafeWrite(Deps d, string name, IReadOnlyList<string> lines, EmergencyReport r)
        {
            try { d.WriteEvidenceFile(name, string.Join(Environment.NewLine, lines)); }
            catch (Exception ex) { r.Problems.Add($"Could not save {name}: {ex.Message}"); }
        }

        private static List<string> SummaryHeader(EmergencyReport r) =>
        [
            $"MiniLauncher — chế độ khẩn cấp",
            $"Lúc: {r.At:yyyy-MM-dd HH:mm:ss}",
            $"Lý do: {r.Reason}",
            $"Bằng chứng: {r.EvidenceDir}",
            "",
        ];

        // Plain-language Vietnamese summary: what happened, what was found, what to do next.
        private static string BuildSummary(EmergencyReport r)
        {
            var sb = new StringBuilder();
            sb.AppendLine("ĐÃ LÀM:");
            sb.AppendLine(r.GameClosed ? "  ✔ Đã đóng game và tiến trình của nó." : "  ✖ Chưa đóng được game (xem lỗi bên dưới).");
            sb.AppendLine(r.NetworkCut ? "  ✔ Đã cắt mạng của game (hoàn tác được trong launcher)." : "  ✖ Chưa cắt được mạng game.");
            sb.AppendLine(r.Quarantined.Count > 0
                ? $"  ✔ Đã cách ly {r.Quarantined.Count} file tự-chạy lạ (giữ lại để xem, không xoá)."
                : "  • Không thấy file tự-chạy lạ để cách ly.");
            sb.AppendLine();

            sb.AppendLine("TÌM THẤY:");
            sb.AppendLine($"  • {r.ChangedFiles.Count} file bị thay đổi trong thư mục game/data phiên này.");
            if (r.ChangedFiles.Count > 0)
                foreach (string f in r.ChangedFiles.Take(10)) sb.AppendLine($"      {f}");
            if (r.ChangedFiles.Count > 10) sb.AppendLine($"      …(+{r.ChangedFiles.Count - 10} nữa, xem changed-files.txt)");
            sb.AppendLine($"  • {r.Connections.Count} kết nối mạng đang sống của game (xem connections.txt).");
            sb.AppendLine($"  • {r.Processes.Count} tiến trình đang chạy được ghi lại (xem processes.txt).");
            if (r.Quarantined.Count > 0)
                foreach (string q in r.Quarantined.Take(10)) sb.AppendLine($"      cách ly: {q}");
            sb.AppendLine();

            sb.AppendLine("NÊN LÀM TIẾP:");
            sb.AppendLine("  1. Từ điện thoại: đổi mật khẩu Mini World + email, bật 2FA, đăng xuất tất cả thiết bị.");
            sb.AppendLine("  2. Chạy Microsoft Defender Offline scan khi rảnh.");
            sb.AppendLine("  3. Xem thư mục bằng chứng ở trên trước khi dọn gì thêm.");
            sb.AppendLine();
            sb.AppendLine("LƯU Ý: chế độ này DỪNG và GHI LẠI hiện trường. Nó KHÔNG lấy lại được phiên đăng nhập");
            sb.AppendLine("đã bị trộm trước đó — vì vậy bước đổi mật khẩu/2FA ở trên là quan trọng nhất.");

            if (r.Problems.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("LỖI TRONG LÚC CHẠY (một số bước không hoàn tất):");
                foreach (string p in r.Problems) sb.AppendLine($"  ! {p}");
            }
            return sb.ToString();
        }
    }
}
