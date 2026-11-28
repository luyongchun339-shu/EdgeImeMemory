using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace EdgeImeMemory
{
    internal sealed class WindowSnapshot
    {
        public IntPtr Foreground;
        public IntPtr Focus;
        public IntPtr Ime;
        public uint ProcessId;
        public uint FocusThread;
        public RawState Raw;
    }

    internal sealed class ImeInterop
    {
        private const uint WmImeControl = 0x0283;
        private const uint GetConversion = 1, SetConversion = 2, GetOpen = 5, SetOpen = 6;
        private const uint SmtoFlags = 0x0001 | 0x0002 | 0x0020;
        private const uint TimeoutMilliseconds = 80;
        private static readonly int[] GuardKeys = new int[] {
            0x10, 0x11, 0x12, 0x5B, 0x5C, // Shift, Ctrl, Alt, Windows
            0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5,
            0x01, 0x02, 0x04, 0x05, 0x06 // mouse buttons
        };

        public string Capture(Context context, out WindowSnapshot snapshot)
        {
            snapshot = null;
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero) return "waiting_focus";
            uint pid;
            uint foregroundThread = GetWindowThreadProcessId(foreground, out pid);
            if (foregroundThread == 0) return "waiting_focus";
            try
            {
                using (Process process = Process.GetProcessById((int)pid))
                    if (!String.Equals(process.ProcessName, "msedge", StringComparison.OrdinalIgnoreCase)) return "non_edge";
            }
            catch { return "non_edge"; }
            if (!TitleMatches(foreground, context.Title)) return "wrong_window";
            GuiThreadInfo info = NewGuiThreadInfo();
            if (!GetGUIThreadInfo(foregroundThread, ref info) || info.hwndFocus == IntPtr.Zero) return "waiting_focus";
            uint focusPid;
            uint focusThread = GetWindowThreadProcessId(info.hwndFocus, out focusPid);
            if (focusThread == 0 || focusPid != pid) return "waiting_focus";
            long language = GetKeyboardLayout(focusThread).ToInt64() & 0xFFFF;
            if (language != 0x0804) return "non_pinyin";
            if ((GetKeyState(0x14) & 1) != 0) return "caps_lock";
            if (AnyGuardKeyDown()) return "keys_down";
            IntPtr ime = ImmGetDefaultIMEWnd(info.hwndFocus);
            if (ime == IntPtr.Zero) return "unreadable";
            int conversion, open;
            if (!Query(ime, GetConversion, IntPtr.Zero, out conversion) ||
                !Query(ime, GetOpen, IntPtr.Zero, out open)) return "unreadable";
            if (conversion < 0 || conversion > 65535 || (open != 0 && open != 1)) return "unreadable";
            WindowSnapshot result = new WindowSnapshot {
                Foreground = foreground, Focus = info.hwndFocus, Ime = ime,
                ProcessId = pid, FocusThread = focusThread,
                Raw = new RawState { Conversion = conversion, Open = open, Layout = "0804" }
            };
            if (!StillFocused(context, result)) return "waiting_focus";
            snapshot = result;
            return null;
        }

        public bool StillFocused(Context context, WindowSnapshot snapshot)
        {
            if (snapshot == null || GetForegroundWindow() != snapshot.Foreground) return false;
            uint pid;
            uint thread = GetWindowThreadProcessId(snapshot.Foreground, out pid);
            if (pid != snapshot.ProcessId || !TitleMatches(snapshot.Foreground, context.Title)) return false;
            GuiThreadInfo info = NewGuiThreadInfo();
            if (!GetGUIThreadInfo(thread, ref info) || info.hwndFocus != snapshot.Focus) return false;
            if ((GetKeyboardLayout(snapshot.FocusThread).ToInt64() & 0xFFFF) != 0x0804) return false;
            if ((GetKeyState(0x14) & 1) != 0 || AnyGuardKeyDown()) return false;
            return ImmGetDefaultIMEWnd(snapshot.Focus) == snapshot.Ime;
        }

        public bool SetMode(Context context, WindowSnapshot snapshot, string desired, Func<bool> stillCurrent)
        {
            if (!context.Calibration.Valid || !stillCurrent() || !StillFocused(context, snapshot)) return false;
            int ignored;
            if (context.Calibration.UsesConversion)
            {
                int value = context.Calibration.DesiredConversion(snapshot.Raw, desired);
                return Query(snapshot.Ime, SetConversion, new IntPtr(value), out ignored);
            }
            return Query(snapshot.Ime, SetOpen, new IntPtr(context.Calibration.DesiredOpen(desired)), out ignored);
        }

        public bool ToggleShift(Context context, WindowSnapshot snapshot, Func<bool> stillCurrent)
        {
            if (!context.Calibration.Valid || context.Calibration.ReadMode(snapshot.Raw) == null) return false;
            if (!stillCurrent() || !StillFocused(context, snapshot)) return false;
            Input[] inputs = new Input[2];
            inputs[0].type = 1;
            inputs[0].data.keyboard.wVk = 0xA0;
            inputs[1].type = 1;
            inputs[1].data.keyboard.wVk = 0xA0;
            inputs[1].data.keyboard.dwFlags = 2;
            int size = Marshal.SizeOf(typeof(Input));
            uint inserted = SendInput(2, inputs, size);
            // A rare partial insertion must not leave a synthetic modifier down.
            if (inserted == 1) SendInput(1, new Input[] { inputs[1] }, size);
            return inserted == 2;
        }

        private static bool Query(IntPtr ime, uint command, IntPtr argument, out int value)
        {
            UIntPtr result;
            IntPtr success = SendMessageTimeout(ime, WmImeControl, new UIntPtr(command), argument,
                SmtoFlags, TimeoutMilliseconds, out result);
            value = success == IntPtr.Zero ? -1 : unchecked((int)result.ToUInt64());
            return success != IntPtr.Zero;
        }
        private static bool AnyGuardKeyDown()
        {
            foreach (int key in GuardKeys) if ((GetAsyncKeyState(key) & 0x8000) != 0) return true;
            return false;
        }
        private static bool TitleMatches(IntPtr window, string expected)
        {
            if (String.IsNullOrEmpty(expected)) return false;
            StringBuilder text = new StringBuilder(4096);
            GetWindowText(window, text, text.Capacity);
            return text.ToString().IndexOf(expected, StringComparison.Ordinal) >= 0;
        }
        private static GuiThreadInfo NewGuiThreadInfo()
        {
            return new GuiThreadInfo { cbSize = (uint)Marshal.SizeOf(typeof(GuiThreadInfo)) };
        }
        internal static int InputStructureSize() { return Marshal.SizeOf(typeof(Input)); }

        [StructLayout(LayoutKind.Sequential)] private struct Rect { public int left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo
        {
            public uint cbSize, flags;
            public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
            public Rect rcCaret;
        }
        [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput
        {
            public ushort wVk, wScan;
            public uint dwFlags, time;
            public UIntPtr dwExtraInfo;
        }
        [StructLayout(LayoutKind.Sequential)] private struct MouseInput
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public UIntPtr dwExtraInfo;
        }
        [StructLayout(LayoutKind.Sequential)] private struct HardwareInput { public uint uMsg; public ushort wParamL, wParamH; }
        [StructLayout(LayoutKind.Explicit)] private struct InputUnion
        {
            [FieldOffset(0)] public MouseInput mouse;
            [FieldOffset(0)] public KeyboardInput keyboard;
            [FieldOffset(0)] public HardwareInput hardware;
        }
        [StructLayout(LayoutKind.Sequential)] private struct Input { public uint type; public InputUnion data; }

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", SetLastError = true)] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo info);
        [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint idThread);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")] private static extern short GetKeyState(int vKey);
        [DllImport("imm32.dll")] private static extern IntPtr ImmGetDefaultIMEWnd(IntPtr hWnd);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint message, UIntPtr wParam,
            IntPtr lParam, uint flags, uint timeout, out UIntPtr result);
        [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
    }
}
