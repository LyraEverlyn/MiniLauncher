using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using MiniLauncher.Services;

namespace MiniLauncher.Views
{
    /// <summary>
    /// The two ways to trigger the emergency response from inside the game: Ctrl+Alt+Shift+F12, and holding Shift
    /// while typing S O S.
    /// </summary>
    internal sealed class EmergencyHotkeys
    {
        private readonly SosSequence _sos = new();

        /// <summary>Forgets a half-typed gesture.</summary>
        public void Reset() => _sos.Reset();

        /// <summary>Starts listening. Call once the window has a handle.</summary>
        public void Attach(Window window)
        {
            try
            {
                IntPtr handle = new WindowInteropHelper(window).Handle;
                HwndSource.FromHwnd(handle)?.AddHook(WndProc);
                // Ctrl+Alt+Shift+F12 — a global hotkey, so it fires even while the game has focus and the
                // launcher window is hidden. Kept as a backup for the "Shift + S O S" gesture below.
                RegisterHotKey(handle, EmergencyHotkeyId, MOD_CONTROL | MOD_ALT | MOD_SHIFT, VK_F12);

                // Raw Input (background sink) so the memorable gesture "hold Shift and type S O S" is seen even
                // while the game has focus. Raw Input only receives key events — it is not a hook into the game,
                // so it does not touch the game process (no injection / no ban risk).
                var rid = new RAWINPUTDEVICE
                {
                    usUsagePage = 0x01, // generic desktop
                    usUsage = 0x06,     // keyboard
                    dwFlags = RIDEV_INPUTSINK,
                    hwndTarget = handle,
                };
                RegisterRawInputDevices([rid], 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            }
            catch { /* the gesture/hotkey are a convenience; the tray item and log-window button still work */ }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY && wParam.ToInt32() == EmergencyHotkeyId)
            {
                EmergencyController.Fire("phím tắt khẩn cấp (Ctrl+Alt+Shift+F12)", manual: true);
                handled = true;
            }
            else if (msg == WM_INPUT)
            {
                HandleRawInput(lParam);
            }
            return IntPtr.Zero;
        }

        private void HandleRawInput(IntPtr hRawInput)
        {
            // Only look at keys while a game session is active — outside a session nothing is read.
            if (!EmergencyController.IsArmed) return;
            try
            {
                uint size = 0;
                GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref size, (uint)Marshal.SizeOf<RAWINPUTHEADER>());
                if (size == 0) return;
                IntPtr buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    if (GetRawInputData(hRawInput, RID_INPUT, buffer, ref size,
                            (uint)Marshal.SizeOf<RAWINPUTHEADER>()) != size) return;
                    var raw = Marshal.PtrToStructure<RAWINPUT>(buffer);
                    if (raw.header.dwType != RIM_TYPEKEYBOARD) return;
                    if ((raw.keyboard.Flags & RI_KEY_BREAK) != 0) return; // key-up: ignore

                    bool shiftDown = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                    if (_sos.KeyDown(raw.keyboard.VKey, shiftDown, DateTime.Now))
                        EmergencyController.Fire("cử chỉ khẩn cấp (Shift + S O S)", manual: true);
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            catch { /* a malformed raw-input packet must never crash the launcher */ }
        }

        private const int WM_INPUT = 0x00FF;
        private const uint RIDEV_INPUTSINK = 0x00000100;
        private const uint RID_INPUT = 0x10000003;
        private const uint RIM_TYPEKEYBOARD = 1;
        private const ushort RI_KEY_BREAK = 1;
        private const int VK_SHIFT = 0x10;

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE { public ushort usUsagePage, usUsage; public uint dwFlags; public IntPtr hwndTarget; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER { public uint dwType, dwSize; public IntPtr hDevice, wParam; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWKEYBOARD
        {
            public ushort MakeCode, Flags, Reserved, VKey;
            public uint Message, ExtraInformation;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUT { public RAWINPUTHEADER header; public RAWKEYBOARD keyboard; }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint num, uint size);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputData(IntPtr hRawInput, uint command, IntPtr data, ref uint size, uint headerSize);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private const int EmergencyHotkeyId = 0xBEEF;
        private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4;
        private const uint VK_F12 = 0x7B;
        private const int WM_HOTKEY = 0x0312;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    }
}
