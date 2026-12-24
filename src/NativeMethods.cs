using System;
using System.Runtime.InteropServices;

namespace InstantDesktop
{
    /// <summary>
    /// Shared identity constants used across the tray menu, logs, mutex, and startup entry.
    /// Keeping these in one place avoids mismatched version numbers across files.
    /// </summary>
    internal static class AppInfo
    {
        public const string Name = "InstantDesktop";
        public const string Version = "2.2.0";
        public const string MutexName = "Local\\InstantDesktop_SingleInstance";
        public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    }

    /// <summary>
    /// Windows (Win32) API declarations, constants, and keyboard input structs.
    /// These are all official, documented APIs from user32.dll and kernel32.dll—
    /// no DLL injection or undocumented system hooks are used anywhere in this app.
    /// </summary>
    internal static class NativeMethods
    {
        // --- Hook and window message IDs ---
        public const int WH_KEYBOARD_LL = 13;        // Global low-level keyboard hook
        public const int WM_KEYDOWN = 0x0100;        // Normal key pressed
        public const int WM_KEYUP = 0x0101;          // Normal key released
        public const int WM_SYSKEYDOWN = 0x0104;     // Key pressed while Alt is held
        public const int WM_SYSKEYUP = 0x0105;       // Key released while Alt is held
        public const int WM_SETTINGCHANGE = 0x001A;  // Tells a window a system setting changed
        public const int WM_POWERBROADCAST = 0x0218; // Fired on Sleep / Modern Standby wake
        public const int WM_HOTKEY = 0x0312;         // Fired when a kernel-registered hotkey is pressed

        // --- Power broadcast events (Modern Standby & classic sleep) ---
        public const int PBT_APMRESUMESUSPEND = 0x0007;
        public const int PBT_APMRESUMEAUTOMATIC = 0x0012;

        // --- RegisterHotKey modifier flags ---
        public const uint MOD_SHIFT = 0x0004;
        public const uint MOD_WIN = 0x0008;

        // --- Hook and system-parameter flags ---
        public const uint LLKHF_INJECTED = 0x10;             // Set on keys sent by software (SendInput)
        public const uint SPI_SETCLIENTAREAANIMATION = 0x1043; // Controls "Animate controls & elements inside Windows"
        public const uint SMTO_ABORTIFHUNG = 0x0002;         // Don't wait forever if a target window is frozen

        // --- Virtual-key codes (US/India QWERTY layout) ---
        public const int VK_TAB = 0x09;
        public const int VK_LEFT = 0x25;
        public const int VK_RIGHT = 0x27;
        public const int VK_LWIN = 0x5B;
        public const int VK_RWIN = 0x5C;
        public const int VK_LSHIFT = 0xA0;
        public const int VK_RSHIFT = 0xA1;
        public const int VK_LCONTROL = 0xA2;
        public const int VK_RCONTROL = 0xA3;
        public const int VK_LMENU = 0xA4;       // Left Alt
        public const int VK_RMENU = 0xA5;       // Right Alt
        public const int VK_OEM_COMMA = 0xBC;   // ',' / '<' key
        public const int VK_OEM_PERIOD = 0xBE;  // '.' / '>' key

        // --- SendInput constants ---
        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001; // Required for arrow keys and Win keys
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint MAPVK_VK_TO_VSC = 0;            // Convert virtual-key code to hardware scan code

        // Signature Windows expects for our low-level keyboard callback function.
        public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        // Data Windows passes into our keyboard hook for every key press or release.
        [StructLayout(LayoutKind.Sequential)]
        public struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        // SendInput expects a C union containing MOUSEINPUT, KEYBDINPUT, and HARDWAREINPUT.
        // Even though we only send keyboard events, MOUSEINPUT must be included here so the
        // struct has the exact size Windows expects (40 bytes on 64-bit, 28 bytes on 32-bit).
        // If the size is wrong, SendInput silently returns 0 and sends nothing.
        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT
        {
            public uint type;
            public INPUTUNION u;
        }

        // --- Win32 function imports ---
        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, uint msg, UIntPtr wParam, string lParam,
            uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        // --- Small, readable helpers built on top of the Win32 calls above ---

        public static int InputSize
        {
            get { return Marshal.SizeOf(typeof(INPUT)); }
        }

        /// <summary>
        /// Returns true if the specified key is currently held down.
        /// Windows stores the live "currently down" state in the highest bit (0x8000).
        /// </summary>
        public static bool IsKeyDown(int vk)
        {
            return (GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        /// <summary>
        /// Builds a single keyboard press or release event, including its hardware scan code
        /// so Windows shell shortcuts (like Ctrl+Win+Arrow and Alt+Tab) handle it reliably.
        /// </summary>
        public static INPUT CreateKeyInput(ushort vk, bool extended, bool keyUp)
        {
            uint flags = 0;
            if (extended) flags |= KEYEVENTF_EXTENDEDKEY;
            if (keyUp) flags |= KEYEVENTF_KEYUP;

            INPUT input = new INPUT();
            input.type = INPUT_KEYBOARD;
            input.u.ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC),
                dwFlags = flags,
                time = 0,
                dwExtraInfo = IntPtr.Zero
            };
            return input;
        }

        /// <summary>
        /// Sends a sequence of keyboard events to Windows and returns how many were accepted.
        /// </summary>
        public static uint SendKeys(INPUT[] inputs)
        {
            return SendInput((uint)inputs.Length, inputs, InputSize);
        }
    }
}
