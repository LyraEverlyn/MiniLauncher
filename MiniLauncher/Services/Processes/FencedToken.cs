using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace MiniLauncher.Services
{
    /// <summary>
    /// The access token for a game that <see cref="GameReadFence"/> has to stop. Like <see cref="NormalUserToken"/> it
    /// has no administrator rights, but it also carries <see cref="GameReadFence.GameMark"/> and has no privileges at
    /// all, not even the one that lets every ordinary program skip the checks on parent folders.
    /// </summary>
    /// <remarks>
    /// Windows has no call to add an identity to a token. It does check a "restricted" token twice, once as the user and
    /// once as a second list of identities, and both must be allowed. The second list here is everything the user is,
    /// plus the mark. So the game can reach just what it could before, except where the mark is denied.
    /// </remarks>
    internal static class FencedToken
    {
        public static SafeAccessTokenHandle Create(bool low, LogSink log, int variant = -1)
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenAllAccess, out var own)) throw new Win32Exception();
            using (own)
            {
                var user = WindowsIdentity.GetCurrent().User!;
                byte[] privileges = Query(own, TokenPrivileges);
                if (variant < 0) variant = Variant;
                bool keepTraverse = true, restrict = true;
                SecurityIdentifier logon = EnabledGroups(own).FirstOrDefault(g => g.Value.StartsWith("S-1-5-5-")) ?? new("S-1-1-0");
                SecurityIdentifier[] identities = variant switch
                {
                    0 => [.. EnabledGroups(own), user, GameReadFence.GameMark],
                    1 => [.. EnabledGroups(own).Where(g => g.Value != "S-1-5-11"), new("S-1-5-12"), GameReadFence.GameMark],
                    2 => [new("S-1-1-0"), logon, new("S-1-5-12"), new("S-1-15-2-1"), new("S-1-15-2-2"), GameReadFence.GameMark],
                    _ => [new("S-1-1-0"), logon, new("S-1-5-12"), GameReadFence.GameMark],
                };
                identities = identities.Distinct().ToArray();

                using var disabled = new SidList(AdministratorGroups);
                using var second = new SidList(identities);
                // TOKEN_PRIVILEGES is a count followed by the array the call wants.
                var pinned = GCHandle.Alloc(privileges, GCHandleType.Pinned);
                SafeAccessTokenHandle token;
                try
                {
                    if (!CreateRestrictedToken(own, keepTraverse ? 1u : 0u, disabled.Count, disabled.Pointer,
                            keepTraverse ? 0u : BitConverter.ToUInt32(privileges), pinned.AddrOfPinnedObject() + 4,
                            restrict ? second.Count : 0u, second.Pointer, out token))
                        throw new Win32Exception();
                }
                finally { pinned.Free(); }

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

        public static int Variant = 0;
        private static readonly SecurityIdentifier[] AdministratorGroups =
        [
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
            new("S-1-5-114"), // local account that is a member of Administrators
            new(WellKnownSidType.BuiltinPowerUsersSid, null),
            new(WellKnownSidType.BuiltinBackupOperatorsSid, null),
        ];

        // An administrator's token makes the Administrators group the owner of everything it creates and leaves the
        // user out of the default permissions. Without that group the game could not open its own objects.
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
        private const int TokenGroups = 2, TokenPrivileges = 3, TokenOwner = 4, TokenDefaultDacl = 6;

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
