using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Permission entries for the game alone. They name <see cref="GameMark"/>, an identity that only a token made by
    /// <see cref="FencedToken"/> carries, so browsers, Discord and every other program are not affected, even if an
    /// entry is left behind.
    /// </summary>
    /// <remarks>
    /// The token by itself already keeps the game out of the user's folder. These entries let it into its own folders,
    /// and hide folders elsewhere that Windows opens to every user, as it does on a second drive. "Hide" is weaker than
    /// "close": the game cannot see what is in the folder, but can still open a file whose exact path it knows.
    /// </remarks>
    public static class GameReadFence
    {
        /// <summary>An identity made up for this purpose; no account has it.</summary>
        public static readonly SecurityIdentifier GameMark = new("S-1-5-21-1853042617-2790164453-3318207941-1204");

        // Read data / list folder, and execute / pass through folder. The bits mean the same for files and folders.
        private const int Denied = 0x01 | 0x20;

        // Lets Windows' own functions confirm that a folder exists, without showing what is in it.
        private const int SeeThatItExists = 0x80 | 0x20000 | 0x100000; // read attributes, read permissions, synchronize

        /// <summary>Stops the game listing the folder, or reading the file.</summary>
        public static void Hide(string path) => Edit(path, AceQualifier.AccessDenied, Denied);

        /// <summary>Lets the game see that the folder exists and nothing more.</summary>
        public static void ShowExistence(string folder) => Edit(folder, AceQualifier.AccessAllowed, SeeThatItExists);

        /// <summary>Takes away what <see cref="Hide"/> or <see cref="ShowExistence"/> added.</summary>
        public static void Reset(string path) => Edit(path, null, 0);

        /// <summary>
        /// Gives the game one of its own folders with everything in it, now and later. The first time this changes every
        /// file in it, which can take minutes. Call it off the UI thread.
        /// </summary>
        /// <returns>False when the folder had been given to the game before.</returns>
        public static bool Allow(string folder)
        {
            if (HasEntry(folder)) return false;
            AllowOne(folder);
            return true;
        }

        /// <summary>
        /// Gives the game what was moved into its folder from elsewhere, because moving a file keeps its old permissions.
        /// Looks at every file, so it is slow in a large folder.
        /// </summary>
        /// <returns>How many files and folders had to be changed.</returns>
        public static int AllowMovedIn(string folder, CancellationToken stop = default)
        {
            int changed = 0;
            var everything = new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true,
            };
            Parallel.ForEach(Directory.EnumerateFileSystemEntries(folder, "*", everything), new ParallelOptions { CancellationToken = stop }, path =>
            {
                try
                {
                    if (Read(path).DiscretionaryAcl is not { } acl || acl.Cast<GenericAce>().Any(NamesTheGame)) return;
                    AllowOne(path);
                    Interlocked.Increment(ref changed);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception) { /* gone, or in use */ }
            });
            return changed;
        }

        private static void AllowOne(string path)
        {
            const FileSystemRights rights = FileSystemRights.Modify | FileSystemRights.Synchronize;
            if (Directory.Exists(path))
            {
                var info = new DirectoryInfo(path);
                var security = info.GetAccessControl(AccessControlSections.Access);
                security.SetAccessRule(new FileSystemAccessRule(GameMark, rights,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                info.SetAccessControl(security);
            }
            else
            {
                var info = new FileInfo(path);
                var security = info.GetAccessControl(AccessControlSections.Access);
                security.SetAccessRule(new FileSystemAccessRule(GameMark, rights, AccessControlType.Allow));
                info.SetAccessControl(security);
            }
        }

        /// <summary>True when the file or folder itself has an entry for the game.</summary>
        public static bool HasEntry(string path) =>
            Read(path).DiscretionaryAcl is { } acl && acl.Cast<GenericAce>().Any(IsMine);

        /// <summary>
        /// Tries to read as the game would, and returns why <paramref name="path"/> is still readable, or null when
        /// Windows refuses it. For a folder, something inside it is tried as well.
        /// </summary>
        public static string? FindLeak(SafeAccessTokenHandle gameToken, string path)
        {
            if (!Directory.Exists(path))
                return IsRefused(gameToken, () => Open(path)) ? null : "the file is not refused";

            string? inside = null;
            try { inside = Directory.EnumerateFileSystemEntries(path).FirstOrDefault(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* closed to us as well */ }

            if (!IsRefused(gameToken, () => List(path))) return "the folder can be listed";
            if (inside != null && !IsRefused(gameToken, () => Open(inside))) return $"{inside} can be opened";
            return null;
        }

        /// <summary>True when the game cannot list the folder or read the file. Says nothing about what is inside.</summary>
        public static bool IsHidden(SafeAccessTokenHandle gameToken, string path) => IsRefused(gameToken, () => Open(path));

        /// <summary>Whether the game can list the folder, which it needs for its own folders.</summary>
        public static bool CanRead(SafeAccessTokenHandle gameToken, string folder) => WindowsIdentity.RunImpersonated(gameToken, () =>
        {
            try { List(folder); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        });

        private static void Open(string path)
        {
            if (Directory.Exists(path)) List(path);
            else new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete).Dispose();
        }

        private static void List(string folder)
        {
            using var entries = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
            entries.MoveNext();
        }

        // Only "access denied" counts. Any other failure, such as a file in use, is not a protection.
        private static bool IsRefused(SafeAccessTokenHandle gameToken, Action read) => WindowsIdentity.RunImpersonated(gameToken, () =>
        {
            try { read(); return false; }
            catch (UnauthorizedAccessException) { return true; }
            catch (IOException) { return false; }
        });

        private static bool NamesTheGame(GenericAce ace) => ace is CommonAce c && c.SecurityIdentifier == GameMark;

        private static bool IsMine(GenericAce ace) => NamesTheGame(ace) && !ace.IsInherited;

        private static void Edit(string path, AceQualifier? qualifier, int mask)
        {
            var descriptor = Read(path);
            // No list at all means "everyone may do everything" and cannot hold an entry for the game alone.
            if (descriptor.DiscretionaryAcl is not { } acl)
            {
                if (qualifier == null) return;
                throw new IOException("the drive or folder does not support permissions");
            }

            bool changed = false;
            for (int i = acl.Count - 1; i >= 0; i--)
                if (IsMine(acl[i])) { acl.RemoveAce(i); changed = true; }
            if (qualifier is { } kind) acl.InsertAce(0, new CommonAce(AceFlags.None, kind, mask, GameMark, false, null));
            else if (!changed) return;

            // Windows drops the "inherited" marking of the list unless asked to keep it.
            var flags = descriptor.ControlFlags;
            if (flags.HasFlag(ControlFlags.DiscretionaryAclAutoInherited)) flags |= ControlFlags.DiscretionaryAclAutoInheritRequired;
            var updated = new RawSecurityDescriptor(flags, null, null, null, acl);
            byte[] bytes = new byte[updated.BinaryLength];
            updated.GetBinaryForm(bytes, 0);
            // SetFileSecurity, unlike the newer calls, changes this one object and does not walk the files below it.
            if (!SetFileSecurityW(path, DaclSecurityInformation, bytes)) throw new Win32Exception();
        }

        private static RawSecurityDescriptor Read(string path)
        {
            GetFileSecurityW(path, DaclSecurityInformation, null, 0, out uint size);
            if (size == 0) throw new Win32Exception();
            byte[] bytes = new byte[size];
            if (!GetFileSecurityW(path, DaclSecurityInformation, bytes, size, out _)) throw new Win32Exception();
            return new RawSecurityDescriptor(bytes, 0);
        }

        private const uint DaclSecurityInformation = 4;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileSecurityW(string path, uint information, byte[]? descriptor, uint length, out uint needed);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileSecurityW(string path, uint information, byte[] descriptor);
    }
}
