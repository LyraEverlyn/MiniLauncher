using System.Diagnostics;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Thin wrapper around <c>icacls /setintegritylevel</c>. Setting a Windows mandatory label is how the
    /// launcher both (a) labels the game's own folders Low so a Low-integrity game can still write to them, and
    /// (b) adds a No-Read-Up policy to sensitive folders so a Low-integrity game cannot read them. Centralised
    /// here so both callers share the same robust process handling.
    /// </summary>
    public static class IntegrityLabeler
    {
        /// <summary>
        /// Apply <paramref name="spec"/> (e.g. "(OI)(CI)L", "(OI)(CI)M", "(OI)(CI)(NR)M") to <paramref name="dir"/>
        /// and its tree. Returns the icacls exit code, or -1 if the process could not be started. With /C a single
        /// locked file makes the exit code non-zero while the folder is mostly labelled, so the caller decides
        /// what non-zero means.
        /// NOTE: blocks until icacls exits and can take minutes on a large tree — call it off the UI thread.
        /// </summary>
        public static int Set(string dir, string spec, LogSink log)
        {
            try
            {
                // (OI)(CI) in the spec makes new children inherit; /T applies to existing children; /C /Q keep it
                // quiet and tolerant of locked files.
                var psi = new ProcessStartInfo("icacls", $"\"{dir}\" /setintegritylevel {spec} /T /C /Q")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var p = Process.Start(psi);
                if (p == null) return -1;
                // Drain both pipes concurrently BEFORE WaitForExit: icacls can print a line per skipped file and
                // a full pipe buffer would otherwise deadlock (it blocks writing, we block waiting).
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                p.WaitForExit();
                string err = stderr.GetAwaiter().GetResult();
                _ = stdout.GetAwaiter().GetResult();
                if (p.ExitCode != 0 && !string.IsNullOrWhiteSpace(err))
                    log.Info($"integrity: icacls notes for {dir}: {err.Trim().Split('\n').LastOrDefault()?.Trim()}");
                return p.ExitCode;
            }
            catch (Exception ex)
            {
                log.Warn($"integrity: icacls failed for {dir}: {ex.Message}");
                return -1;
            }
        }
    }
}
