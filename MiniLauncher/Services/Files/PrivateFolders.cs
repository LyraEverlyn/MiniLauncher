using System.IO;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Which of the user's files and folders the game has no business reading: everything except the Mini World
    /// folders and what Windows itself needs to run a program.
    /// </summary>
    /// <remarks>
    /// AppData\Local and LocalLow are private as a whole. In AppData\Roaming only the Mini World folders stay
    /// readable. The rest of the user's folder (Documents, Desktop, Downloads, .ssh, …) and everything at the root of
    /// each drive is private too, apart from the Windows folders on the system drive.
    /// </remarks>
    /// <param name="keep">Folders the game must be able to read; nothing that contains one is ever listed.</param>
    public sealed class PrivateFolders(string userProfile, string roaming, string local, string systemDrive,
        IReadOnlyList<string> otherDrives, IReadOnlyList<string> keep)
    {
        // The game calls its data folders "miniworddata…", without the "l", so both spellings count.
        private static readonly string[] GameNames = ["miniworld", "miniword"];

        // Programs and their libraries. A program cannot start without these.
        private static readonly string[] SystemFolders =
            ["Windows", "Program Files", "Program Files (x86)", "ProgramData", "Users"];

        public static PrivateFolders OfThisPc(IReadOnlyList<string> keep)
        {
            string system = Path.GetPathRoot(Environment.SystemDirectory)!;
            string[] others = [.. DriveInfo.GetDrives()
                .Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady)
                .Select(d => d.Name)
                .Where(d => !d.Equals(system, StringComparison.OrdinalIgnoreCase))];
            return new PrivateFolders(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                system, others, keep);
        }

        public static bool IsGameFolder(string path)
        {
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            return GameNames.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>The Mini World folders in Roaming plus the folders the caller asked to keep.</summary>
        public IReadOnlyList<string> Readable() =>
            [.. Entries(roaming).Where(IsGameFolder).Where(Directory.Exists)
                .Concat(keep.Where(Directory.Exists)).Distinct(StringComparer.OrdinalIgnoreCase)];

        /// <summary>The topmost private files and folders that exist now.</summary>
        public IReadOnlyList<string> Find()
        {
            string appData = Path.GetDirectoryName(roaming)!;
            IEnumerable<string> found =
            [
                local, // first: it is the one that must never be missing
                .. Entries(appData).Where(p => !Same(p, roaming)),
                .. Entries(roaming).Where(p => !IsGameFolder(p)),
                .. Entries(userProfile).Where(p => !Contains(p, roaming)),
                .. Entries(systemDrive).Where(p => !SystemFolders.Contains(Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                                                   && !Contains(p, userProfile)),
                .. otherDrives.SelectMany(Entries).Where(p => !IsGameFolder(p)),
            ];
            return [.. found.Where(p => !keep.Any(k => Contains(p, k)))
                            .Distinct(StringComparer.OrdinalIgnoreCase)];
        }

        // Leaves out what Windows manages itself (recycle bin, page file, the registry hives) and links, whose
        // target is what counts and is reached through its real path.
        private static IEnumerable<string> Entries(string folder)
        {
            const FileAttributes managed = FileAttributes.Hidden | FileAttributes.System;
            try
            {
                return [.. new DirectoryInfo(folder)
                    .EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true })
                    .Where(e => (e.Attributes & managed) != managed && e.LinkTarget == null)
                    .Select(e => e.FullName)];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        }

        private static bool Same(string a, string b) =>
            Path.TrimEndingDirectorySeparator(a).Equals(Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

        private static bool Contains(string folder, string path) =>
            Same(folder, path) || path.StartsWith(
                Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
