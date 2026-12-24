using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MiniLauncher.Services
{
    /// <summary>Makes the access token the game is started with, so it never gets the launcher's rights.</summary>
    internal static class NormalUserToken
    {
        // A primary token for a plain, non-administrator user. SAFER's NORMALUSER level makes the Administrators
        // group deny-only and strips privileges, so the game cannot act as admin. SAFER does NOT reliably lower
        // the integrity label, so we also set it to Medium explicitly — otherwise a child of the elevated
        // launcher could still run at High integrity. The caller closes the returned handle.
        public static IntPtr Create(bool low, Action<string> log)
        {
            if (!SaferCreateLevel(SAFER_SCOPEID_USER, SAFER_LEVELID_NORMALUSER, SAFER_LEVEL_OPEN,
                    out IntPtr level, IntPtr.Zero))
                throw new Win32Exception();
            try
            {
                if (!SaferComputeTokenFromLevel(level, IntPtr.Zero, out IntPtr token, 0, IntPtr.Zero))
                    throw new Win32Exception();
                SetIntegrity(token, low, log);
                return token;
            }
            finally { SaferCloseLevel(level); }
        }

        // Force the token's integrity level down to Low or Medium (the level the game process runs at). Low is the
        // strongest: a Low process cannot write outside Low-labelled folders. Best-effort: if it fails the game
        // still launches without admin (admin group is deny-only), just at a higher integrity than ideal, so we
        // log rather than abort.
        private static void SetIntegrity(IntPtr token, bool low, Action<string> log)
        {
            // Mandatory Level SID S-1-16-RID: revision 1, 1 sub-authority, authority 16, RID 0x1000 (Low) or
            // 0x2000 (Medium).
            byte rid = low ? (byte)0x10 : (byte)0x20;
            byte[] sid = [1, 1, 0, 0, 0, 0, 0, 16, 0x00, rid, 0x00, 0x00];
            IntPtr pSid = Marshal.AllocHGlobal(sid.Length);
            IntPtr pLabel = IntPtr.Zero;
            try
            {
                Marshal.Copy(sid, 0, pSid, sid.Length);
                var label = new TOKEN_MANDATORY_LABEL
                {
                    Label = new SID_AND_ATTRIBUTES { Sid = pSid, Attributes = SE_GROUP_INTEGRITY },
                };
                int structSize = Marshal.SizeOf<TOKEN_MANDATORY_LABEL>();
                pLabel = Marshal.AllocHGlobal(structSize);
                Marshal.StructureToPtr(label, pLabel, false);
                if (!SetTokenInformation(token, TokenIntegrityLevel, pLabel, (uint)(structSize + sid.Length)))
                    log($"could not lower game token integrity to {(low ? "Low" : "Medium")} (continuing): {new Win32Exception().Message}");
            }
            catch (Exception ex) { log($"could not lower game token integrity (continuing): {ex.Message}"); }
            finally
            {
                if (pLabel != IntPtr.Zero) Marshal.FreeHGlobal(pLabel);
                Marshal.FreeHGlobal(pSid);
            }
        }

        private const uint SAFER_SCOPEID_USER = 2;
        private const uint SAFER_LEVELID_NORMALUSER = 0x20000;
        private const uint SAFER_LEVEL_OPEN = 1;

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SaferCreateLevel(uint scopeId, uint levelId, uint openFlags,
            out IntPtr levelHandle, IntPtr reserved);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SaferComputeTokenFromLevel(IntPtr levelHandle, IntPtr inAccessToken,
            out IntPtr outAccessToken, uint flags, IntPtr reserved);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SaferCloseLevel(IntPtr levelHandle);

        private const int TokenIntegrityLevel = 25;
        private const uint SE_GROUP_INTEGRITY = 0x00000020;

        [StructLayout(LayoutKind.Sequential)]
        private struct SID_AND_ATTRIBUTES { public IntPtr Sid; public uint Attributes; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_MANDATORY_LABEL { public SID_AND_ATTRIBUTES Label; }

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetTokenInformation(IntPtr token, int infoClass, IntPtr info, uint length);
    }
}
