using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Checks the game folder against the trusted baseline (if one was captured) and warns if immutable files were
    /// changed, removed, or if a new program/library appeared. Runs in the background and never blocks the launcher;
    /// a game update legitimately trips this, so it is a warning, not a block.
    /// </summary>
    public sealed class GameFileCheck(IUserPrompts prompts, LogSink log)
    {
        private const string Title = "MiniLauncher — game file check";

        public async Task RunAsync()
        {
            try
            {
                var manifest = await Task.Run(() => GameManifest.Load());
                if (manifest == null) return; // no baseline captured yet

                string gameDir = GameInstall.Dir;
                if (!Directory.Exists(gameDir)) return;

                var report = await Task.Run(() => GameManifest.Verify(gameDir, manifest));
                if (report.Clean)
                {
                    log.Info($"Game-file check OK ({report.Checked} files verified)");
                    return;
                }

                log.Warn($"Game-file check: {report.Modified.Count} modified, {report.Missing.Count} missing, " +
                    $"{report.UnexpectedExecutables.Count} unexpected");
                foreach (string f in report.Modified) log.Warn("  MODIFIED " + f);
                foreach (string f in report.Missing) log.Warn("  MISSING " + f);
                foreach (string f in report.UnexpectedExecutables) log.Warn("  UNEXPECTED " + f);

                if (AskToTrust(report)) await RemakeBaselineAsync(gameDir);
            }
            catch (Exception ex) { log.Warn($"Game-file check failed: {ex.Message}"); }
        }

        private bool AskToTrust(ManifestReport report)
        {
            static string Section(string title, List<string> items) => items.Count == 0 ? "" :
                $"\n\n{title}:\n" + string.Join("\n", items.Take(15).Select(x => "  " + x)) +
                (items.Count > 15 ? $"\n  …(+{items.Count - 15} more)" : "");

            return prompts.Ask(
                "Some game files differ from the trusted baseline." +
                Section("Changed", report.Modified) +
                Section("Missing", report.Missing) +
                Section("New program/library", report.UnexpectedExecutables) +
                "\n\nDid you just update or reinstall the game?" +
                "\n\n• Yes — trust these files and re-make the baseline. Do this ONLY after the " +
                "install/update has fully finished, so a half-installed game is not trusted." +
                "\n• No — keep the current baseline and treat this as a warning.",
                Title, PromptIcon.Warning, defaultYes: false);
        }

        private async Task RemakeBaselineAsync(string gameDir)
        {
            try
            {
                int count = await Task.Run(() => GameManifest.Generate(gameDir));
                log.Info($"Baseline re-made by user from the game-file check: {count} files");
                prompts.Show($"Baseline updated — {count} files are now trusted.", Title, PromptIcon.Information);
            }
            catch (Exception ex)
            {
                log.Warn($"Re-make baseline failed: {ex.Message}");
                prompts.Show($"Could not re-make the baseline:\n{ex.Message}", Title, PromptIcon.Error);
            }
        }
    }
}
