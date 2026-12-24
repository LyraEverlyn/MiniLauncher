namespace MiniLauncher.Services
{
    /// <summary>
    /// A Low-integrity process can't write outside folders it is allowed to, so this first labels the game's own
    /// folders Low (one-time, via icacls) so the game itself can still save; new files it creates inherit that label.
    /// </summary>
    public sealed class FolderIntegrityLayer : ISessionLayer
    {
        public async Task StartAsync(SessionContext context)
        {
            if (!GameLayer.LowIntegrity || GameFolderIntegrity.HasLabels()) return;
            string[] folders = [context.ExeDir, .. context.DataDirs];
            // First-run labelling walks every game file (tens of thousands) and can take minutes. Run it OFF the UI
            // thread so the launcher window keeps pumping messages — otherwise the frozen message queue overflows
            // and the process crashes with Win32 1816 "Not enough quota" (seen on device). The Launch button is
            // already disabled for the whole launch.
            context.Log.Info("Low-integrity: labelling game folders (one-time, this can take a few minutes)…");
            context.View.ShowLaunchStatus("Khóa thư mục game, lần đầu mất vài phút");
            var labelled = await Task.Run(() => GameFolderIntegrity.LabelLow(folders, context.Log));
            context.View.ShowLaunchStatus(null);
            context.Log.Info($"Low-integrity: labelled {labelled.Count} game folder(s) so the Low game can still write");
        }

        public void Dispose() { } // the labels stay, so later launches are quick
    }
}
