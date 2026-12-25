using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace InstantDesktop
{
    /// <summary>
    /// Shared identity constants used across the tray menu, logs, mutex, and startup entry.
    /// Keeping these in one place avoids mismatched version numbers across files.
    /// </summary>
    internal static class AppInfo
    {
        public const string Name = "InstantDesktop";
        public const string Version = "2.4.0";
        public const string MutexName = "Local\\InstantDesktop_SingleInstance";
        public const string QuitEventName = "Local\\InstantDesktop_Quit";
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
        public const int WM_INPUT = 0x00FF;          // Raw Input: "a keyboard event happened"
        public const int WM_TIMER = 0x0113;          // A SetTimer countdown finished
        public const int WM_APP = 0x8000;            // First ID free for our own private messages

        // --- Power broadcast events (Modern Standby & classic sleep) ---
        public const int PBT_APMRESUMESUSPEND = 0x0007;
        public const int PBT_APMRESUMEAUTOMATIC = 0x0012;

        // --- RegisterHotKey modifier flags ---
        public const uint MOD_SHIFT = 0x0004;
        public const uint MOD_WIN = 0x0008;

        // --- Hook and system-parameter flags ---
        public const uint SPI_SETCLIENTAREAANIMATION = 0x1043; // Controls "Animate controls & elements inside Windows"

        // --- Raw Input: identifies "all keyboards", delivered even when we are in the background ---
        private const ushort HID_USAGE_PAGE_GENERIC = 0x01;
        private const ushort HID_USAGE_GENERIC_KEYBOARD = 0x06;
        private const uint RIDEV_INPUTSINK = 0x00000100;

        // --- Byte positions inside KBDLLHOOKSTRUCT (the data Windows passes to our hook) ---
        // Reading the three fields we need directly avoids creating garbage on every keystroke.
        public const int HookOffsetVkCode = 0;
        public const int HookOffsetScanCode = 4;
        public const int HookOffsetFlags = 8;
        public const int HookOffsetTime = 12;
        public const int HookOffsetExtraInfo = 16;

        public const int LLKHF_EXTENDED = 0x01;   // Flag: the key is on the "extended" part (arrows, Win, ...)
        public const int VK_PACKET = 0xE7;        // Not a real key: text typed by an app or on-screen keyboard

        // Every key we send carries this label ("IDSH"), so the hook can recognise and skip its
        // own keys while still reacting to keys re-sent by tools such as PowerToys.
        public static readonly IntPtr OwnInputTag = new IntPtr(0x49445348);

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
        public const int VK_1 = 0x31;           // Number row; 2 to 9 follow directly after it
        public const int VK_9 = 0x39;
        public const int VK_OEM_3 = 0xC0;       // '`' / '~' key, left of 1
        public const int VK_UNUSED = 0xE8;      // Not on any keyboard and ignored by apps

        // --- Finding and activating windows ---
        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TOPMOST = 0x00000008;
        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_NOACTIVATE = 0x08000000;
        public const uint REG_NOTIFY_CHANGE_LAST_SET = 0x00000004;

        // --- SendInput constants ---
        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001; // Required for arrow keys and Win keys
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint MAPVK_VK_TO_VSC = 0;            // Convert virtual-key code to hardware scan code

        // Signature Windows expects for our low-level keyboard callback function.
        public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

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

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER
        {
            public uint Type;
            public uint Size;
            public IntPtr Device;
            public IntPtr WParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWKEYBOARDINPUT
        {
            public RAWINPUTHEADER Header;
            public ushort MakeCode;
            public ushort Flags;
            public ushort Reserved;
            public ushort VKey;
            public uint Message;
            public uint ExtraInformation;
            private long _spare1; // Room for the larger mouse variant of the same Windows structure
            private long _spare2;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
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
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SendNotifyMessage(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int GetWindowLong(IntPtr hWnd, int index);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("advapi32.dll")]
        public static extern int RegNotifyChangeKeyValue(
            SafeRegistryHandle key, [MarshalAs(UnmanagedType.Bool)] bool watchSubtree, uint filter,
            SafeWaitHandle signal, [MarshalAs(UnmanagedType.Bool)] bool asynchronous);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint structSize);

        [DllImport("user32.dll")]
        public static extern int GetMessageTime();

        [DllImport("user32.dll")]
        private static extern uint GetRawInputData(
            IntPtr rawInput, uint command, out RAWKEYBOARDINPUT data, ref uint size, uint headerSize);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern int GetMessage(out MSG msg, IntPtr hWnd, uint filterMin, uint filterMax);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr DispatchMessage(ref MSG msg);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern void PostQuitMessage(int exitCode);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr id, uint delayMs, IntPtr callback);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool KillTimer(IntPtr hWnd, UIntPtr id);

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
        private static INPUT CreateKeyInput(ushort vk, bool keyUp)
        {
            bool isExtended = (vk == VK_LEFT || vk == VK_RIGHT || vk == VK_LWIN || vk == VK_RWIN || vk == VK_RMENU);
            return CreateKeyInput(vk, (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC), isExtended, keyUp);
        }

        private static INPUT CreateKeyInput(ushort vk, ushort scanCode, bool isExtended, bool keyUp)
        {
            uint flags = 0;
            if (isExtended) flags |= KEYEVENTF_EXTENDEDKEY;
            if (keyUp) flags |= KEYEVENTF_KEYUP;

            INPUT input = new INPUT();
            input.type = INPUT_KEYBOARD;
            input.u.ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = scanCode,
                dwFlags = flags,
                time = 0,
                dwExtraInfo = OwnInputTag
            };
            return input;
        }

        /// <summary>
        /// Some keyboards add phantom codes, for example around Print Screen and the arrow keys.
        /// Raw Input reports them with key code 255, and a keyboard hook may never see them.
        /// If the event cannot be read we answer "real", so a dead hook is never overlooked.
        /// </summary>
        public static bool IsRealKey(IntPtr rawInput)
        {
            const uint RID_INPUT = 0x10000003;
            const uint Failed = 0xFFFFFFFF;

            RAWKEYBOARDINPUT data;
            uint size = (uint)Marshal.SizeOf(typeof(RAWKEYBOARDINPUT));
            uint headerSize = (uint)Marshal.SizeOf(typeof(RAWINPUTHEADER));
            if (GetRawInputData(rawInput, RID_INPUT, out data, ref size, headerSize) == Failed) return true;
            return data.VKey < 255;
        }

        /// <summary>
        /// Asks Windows to post a WM_INPUT message to our window for every keyboard event,
        /// whichever app is in front.
        /// </summary>
        public static bool ListenForKeyboardActivity(IntPtr hWnd)
        {
            RAWINPUTDEVICE[] devices = new RAWINPUTDEVICE[1];
            devices[0].usUsagePage = HID_USAGE_PAGE_GENERIC;
            devices[0].usUsage = HID_USAGE_GENERIC_KEYBOARD;
            devices[0].dwFlags = RIDEV_INPUTSINK;
            devices[0].hwndTarget = hWnd;
            return RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE)));
        }

        /// <summary>
        /// Sends on a key event that we held back for a moment, exactly as it arrived.
        /// </summary>
        public static void ReplayKey(int vk, int scanCode, bool isExtended, bool keyUp)
        {
            INPUT[] inputs = new INPUT[1];
            inputs[0] = CreateKeyInput((ushort)vk, (ushort)scanCode, isExtended, keyUp);
            SendInput(1, inputs, InputSize);
        }

        /// <summary>
        /// Sends a sequence of keyboard events to Windows and returns how many were accepted.
        /// The whole sequence goes in as one block, so no other key can slip into the middle.
        /// </summary>
        public static uint SendKeys(KeyStep[] steps)
        {
            INPUT[] inputs = new INPUT[steps.Length];
            for (int i = 0; i < steps.Length; i++)
            {
                inputs[i] = CreateKeyInput((ushort)steps[i].Vk, steps[i].IsUp);
            }
            return SendInput((uint)inputs.Length, inputs, InputSize);
        }
    }
}
