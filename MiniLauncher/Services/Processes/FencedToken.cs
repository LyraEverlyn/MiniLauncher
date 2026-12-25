using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace MiniLauncher.Services
{
    /// <summary>
    /// The access token for a game that may not read the user's files. Like <see cref="NormalUserToken"/> it has no
    /// administrator rights, but it also cannot use what is open to the user alone, only what is open to every user of
    /// the PC or to <see cref="GameReadFence.GameMark"/>.
    /// </summary>
    /// <remarks>
    /// Windows checks a "restricted" token twice, once as the user and once with a second list of identities, and both
    /// must be allowed. Windows gives the user's folder to that user and nobody else, so leaving the user out of the
    /// second list closes the whole folder, including files added later, without a change to any of them. The mark is
    /// in the list so that the game's own folders can be opened again. Web browsers confine their pages the same way.
    /// The price: Windows' own HTTPS (schannel) refuses such a token. The game has OpenSSL built in and does not need it.
    /// </remarks>
    internal static class FencedToken
    {
        public static SafeAccessTokenHandle Create(bool low, LogSink log)
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenAllAccess, out var own)) throw new Win32Exception();
            using (own)
            {
                var user = WindowsIdentity.GetCurrent().User!;
                // Everything the user is except the user. "Authenticated Users" goes too: it is the user by another name.
                var identities = EnabledGroups(own).Where(g => !g.IsWellKnown(WellKnownSidType.AuthenticatedUserSid))
                    .Append(new(WellKnownSidType.RestrictedCodeSid, null)).Append(GameReadFence.GameMark).Distinct().ToArray();

                using var disabled = new SidList(AdministratorGroups);
                using var second = new SidList(identities);
                if (!CreateRestrictedToken(own, DisableMaxPrivilege, disabled.Count, disabled.Pointer, 0, IntPtr.Zero,
                        second.Count, second.Pointer, out var token))
                    throw new Win32Exception();
                try
                {
                    SetOwnerAndDefaults(token, user);
                    NormalUserToken.SetIntegrity(token.DangerousGetHandle(), low, log);
                    return token;
                }
                catch
                {
                    token.Dispose();
                    throw;
                }
            }
        }

        private static readonly SecurityIdentifier[] AdministratorGroups =
        [
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
            new("S-1-5-114"), // local account that is a member of Administrators
            new(WellKnownSidType.BuiltinPowerUsersSid, null),
            new(WellKnownSidType.BuiltinBackupOperatorsSid, null),
        ];

        // An administrator's token makes the Administrators group the owner of everything it creates and leaves the
        // user out of the default permissions. The game needs both itself and the mark to open its own objects.
        private static void SetOwnerAndDefaults(SafeAccessTokenHandle token, SecurityIdentifier user)
        {
            byte[] sid = new byte[user.BinaryLength];
            user.GetBinaryForm(sid, 0);
            SetPointer(token, TokenOwner, sid);

            var acl = new RawSecurityDescriptor($"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;{user.Value})(A;;GA;;;{GameReadFence.GameMark.Value})").DiscretionaryAcl!;
            byte[] bytes = new byte[acl.BinaryLength];
            acl.GetBinaryForm(bytes, 0);
            SetPointer(token, TokenDefaultDacl, bytes);
        }

        // Both settings are a structure with a single pointer in it.
        private static void SetPointer(SafeAccessTokenHandle token, int information, byte[] value)
        {
            var pinned = GCHandle.Alloc(value, GCHandleType.Pinned);
            try
            {
                IntPtr pointer = pinned.AddrOfPinnedObject();
                if (!SetTokenInformation(token, information, ref pointer, (uint)IntPtr.Size)) throw new Win32Exception();
            }
            finally { pinned.Free(); }
        }

        private static List<SecurityIdentifier> EnabledGroups(SafeAccessTokenHandle token)
        {
            const uint enabled = 0x4, denyOnly = 0x10, integrity = 0x20;
            byte[] groups = Query(token, TokenGroups);
            var found = new List<SecurityIdentifier>();
            var pinned = GCHandle.Alloc(groups, GCHandleType.Pinned);
            try
            {
                IntPtr start = pinned.AddrOfPinnedObject();
                int count = Marshal.ReadInt32(start);
                for (int i = 0; i < count; i++)
                {
                    IntPtr entry = start + IntPtr.Size + i * 2 * IntPtr.Size;
                    uint attributes = (uint)Marshal.ReadInt32(entry, IntPtr.Size);
                    if ((attributes & (enabled | denyOnly | integrity)) != enabled) continue;
                    var sid = new SecurityIdentifier(Marshal.ReadIntPtr(entry));
                    if (!AdministratorGroups.Contains(sid)) found.Add(sid);
                }
            }
            finally { pinned.Free(); }
            return found;
        }

        private static byte[] Query(SafeAccessTokenHandle token, int information)
        {
            // Pinned while it is filled in: the groups hold pointers into this same buffer.
            GetTokenInformation(token, information, IntPtr.Zero, 0, out uint size);
            byte[] buffer = GC.AllocateUninitializedArray<byte>((int)size, pinned: true);
            if (!GetTokenInformation(token, information, Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0), size, out _))
                throw new Win32Exception();
            return buffer;
        }

        /// <summary>A native SID_AND_ATTRIBUTES array.</summary>
        private sealed class SidList : IDisposable
        {
            private readonly List<GCHandle> _pins = [];

            public SidList(IReadOnlyCollection<SecurityIdentifier> sids)
            {
                var entries = new IntPtr[sids.Count * 2]; // identity, attributes (always 0)
                int i = 0;
                foreach (var sid in sids)
                {
                    byte[] bytes = new byte[sid.BinaryLength];
                    sid.GetBinaryForm(bytes, 0);
                    entries[i] = Pin(bytes);
                    i += 2;
                }
                Count = (uint)sids.Count;
                Pointer = Pin(entries);
            }

            public uint Count { get; }
            public IntPtr Pointer { get; }

            private IntPtr Pin(object value)
            {
                var pin = GCHandle.Alloc(value, GCHandleType.Pinned);
                _pins.Add(pin);
                return pin.AddrOfPinnedObject();
            }

            public void Dispose() => _pins.ForEach(p => p.Free());
        }

        private const uint TokenAllAccess = 0xF01FF;
        private const uint DisableMaxPrivilege = 1; // all but the one every program needs to open devices
        private const int TokenGroups = 2, TokenOwner = 4, TokenDefaultDacl = 6;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateRestrictedToken(SafeAccessTokenHandle token, uint flags,
            uint disableCount, IntPtr disable, uint privilegeCount, IntPtr privileges,
            uint restrictCount, IntPtr restrict, out SafeAccessTokenHandle result);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int information,
            IntPtr buffer, uint length, out uint needed);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int information,
            ref IntPtr value, uint length);
    }
}
