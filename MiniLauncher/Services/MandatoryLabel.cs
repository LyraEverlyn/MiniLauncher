using System.Runtime.InteropServices;

namespace MiniLauncher.Services
{
    /// <summary>
    /// Sets or clears a Windows mandatory integrity label (the SACL label) on a file or folder, directly through
    /// the native security APIs. icacls /setintegritylevel has NO No-Read-Up flag — passing (NR) just fails with
    /// "parameter is incorrect" and sets nothing — so a real No-Read-Up label must be written this way.
    ///
    /// The label is applied to the top folder with inheritable (OICI) ACEs; SetNamedSecurityInfo propagates it to
    /// existing children too. "No-Read-Up at Medium" means a subject below Medium (the Low-integrity game) cannot
    /// read the object, while the user's own Medium/High apps still can.
    /// </summary>
    internal static class MandatoryLabel
    {
        private const uint SE_FILE_OBJECT = 1;
        private const uint LABEL_SECURITY_INFORMATION = 0x10;
        private const uint SDDL_REVISION_1 = 1;

        // ML = mandatory label; OICI = object+container inherit; NWNR = No-Write-Up + No-Read-Up; ME = Medium.
        private const string NoReadUpSddl = "S:(ML;OICI;NWNR;;;ME)";
        private const string ClearSddl = "S:"; // an empty SACL removes the explicit mandatory label

        /// <summary>Apply No-Read-Up at Medium to <paramref name="path"/> (inherited by children). 0 = success.</summary>
        public static uint SetNoReadUp(string path) => Apply(path, NoReadUpSddl);

        /// <summary>Remove the mandatory label from <paramref name="path"/> (restore default). 0 = success.</summary>
        public static uint Clear(string path) => Apply(path, ClearSddl);

        private static uint Apply(string path, string sddl)
        {
            IntPtr pSd = IntPtr.Zero;
            try
            {
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, out pSd, IntPtr.Zero))
                    return (uint)Marshal.GetLastWin32Error();
                if (!GetSecurityDescriptorSacl(pSd, out _, out IntPtr pSacl, out _))
                    return (uint)Marshal.GetLastWin32Error();
                // pSacl is NULL for the empty "S:" descriptor, which is exactly what clears the label.
                return SetNamedSecurityInfoW(path, SE_FILE_OBJECT, LABEL_SECURITY_INFORMATION,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, pSacl);
            }
            finally { if (pSd != IntPtr.Zero) LocalFree(pSd); }
        }

        /// <summary>Read the label back and confirm a No-Read-Up mandatory label is actually present.</summary>
        public static bool HasNoReadUp(string path)
        {
            IntPtr pSd = IntPtr.Zero;
            try
            {
                uint err = GetNamedSecurityInfoW(path, SE_FILE_OBJECT, LABEL_SECURITY_INFORMATION,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out _, out pSd);
                if (err != 0 || pSd == IntPtr.Zero) return false;
                if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(pSd, SDDL_REVISION_1,
                        LABEL_SECURITY_INFORMATION, out IntPtr sddlPtr, out _))
                    return false;
                try
                {
                    string s = Marshal.PtrToStringUni(sddlPtr) ?? "";
                    // A No-Read-Up label renders as (ML;...;NWNR;;;...) — the access-mask field contains NR.
                    return s.Contains("NR", StringComparison.OrdinalIgnoreCase);
                }
                finally { LocalFree(sddlPtr); }
            }
            catch { return false; }
            finally { if (pSd != IntPtr.Zero) LocalFree(pSd); }
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
            string sddl, uint revision, out IntPtr pSd, IntPtr size);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(
            IntPtr pSd, uint revision, uint secInfo, out IntPtr sddl, out uint len);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetSecurityDescriptorSacl(
            IntPtr pSd, out bool saclPresent, out IntPtr pSacl, out bool saclDefaulted);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint SetNamedSecurityInfoW(string name, uint objectType, uint secInfo,
            IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetNamedSecurityInfoW(string name, uint objectType, uint secInfo,
            IntPtr owner, IntPtr group, IntPtr dacl, out IntPtr sacl, out IntPtr pSd);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr h);
    }
}
