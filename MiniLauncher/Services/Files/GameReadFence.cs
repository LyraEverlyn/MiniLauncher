using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Closes files and folders to the game and to nothing else. Each one gets a single "deny read" entry for
    /// <see cref="GameMark"/>, an identity that only a token made by <see cref="FencedToken"/> carries, so browsers,
    /// Discord and every other program are not affected, even if an entry is left behind.
    /// </summary>
    /// <remarks>
    /// The entry is put on the top folder only. The game's token has also lost the right to skip checks on parent
    /// folders, so Windows refuses everything below a closed folder, including files added later, without a change to
    /// the files themselves. That is why closing even all of AppData\Local takes no time.
    /// </remarks>
    public static class GameReadFence
    {
        /// <summary>An identity made up for this purpose; no account has it.</summary>
        public static readonly SecurityIdentifier GameMark = new("S-1-5-21-1853042617-2790164453-3318207941-1204");

        // Read data / list folder, and execute / pass through folder. The bits mean the same for files and folders.
        private const int Denied = 0x01 | 0x20;

        public static void Close(string path) => Edit(path, close: true);

        public static void Open(string path) => Edit(path, close: false);

        /// <summary>True when the entry is on the file or folder. Says nothing about whether it works.</summary>
        public static bool IsClosed(string path) =>
            Read(path).DiscretionaryAcl is { } acl && acl.Cast<GenericAce>().Any(IsMine);

        /// <summary>
        /// Tries to read as the game would, and returns why <paramref name="path"/> is still readable, or null when
        /// Windows refuses it. For a folder, something inside it is tried as well.
        /// </summary>
        public static string? FindLeak(SafeAccessTokenHandle gameToken, string path)
        {
            if (!Directory.Exists(path))
                return IsRefused(gameToken, () => File.OpenRead(path).Dispose()) ? null : "the file is not refused";

            string? inside = null;
            try { inside = Directory.EnumerateFileSystemEntries(path).FirstOrDefault(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* closed to us as well */ }

            if (!IsRefused(gameToken, () => List(path))) return "the folder can be listed";
            // Even the attributes must be out of reach: that proves that the way through the folder is closed.
            if (inside != null && !IsRefused(gameToken, () => File.GetAttributes(inside))) return $"{inside} can be reached";
            return null;
        }

        /// <summary>Whether the game can list the folder, which it needs for its own folders.</summary>
        public static bool CanRead(SafeAccessTokenHandle gameToken, string folder) => WindowsIdentity.RunImpersonated(gameToken, () =>
        {
            try { List(folder); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        });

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

        private static bool IsMine(GenericAce ace) => ace is CommonAce c && c.SecurityIdentifier == GameMark;

        private static void Edit(string path, bool close)
        {
            var descriptor = Read(path);
            // No list at all means "everyone may do everything" and cannot hold an entry for the game alone.
            if (descriptor.DiscretionaryAcl is not { } acl)
            {
                if (!close) return;
                throw new IOException("the drive or folder does not support permissions");
            }

            bool changed = false;
            for (int i = acl.Count - 1; i >= 0; i--)
                if (IsMine(acl[i])) { acl.RemoveAce(i); changed = true; }
            if (close) acl.InsertAce(0, new CommonAce(AceFlags.None, AceQualifier.AccessDenied, Denied, GameMark, false, null));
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
