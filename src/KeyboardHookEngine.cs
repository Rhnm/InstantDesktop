using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace InstantDesktop
{
    /// <summary>
    /// Connects the shortcut rules in ShortcutLogic to Windows, using only documented Win32 APIs:
    ///   1. Instant Virtual Desktop switching (Ctrl+Win+Arrows and Win+&lt;/&gt;) by silently
    ///      pausing Windows' ClientAreaAnimation flag only during the switch, so browsers and
    ///      Electron apps never receive prefers-reduced-motion: reduce.
    ///   2. macOS-style Win+Tab (and Win+Shift+Tab) mapped to the native Alt+Tab overlay
    ///      while keeping physical Alt+Tab untouched.
    ///
    /// Everything keyboard-related happens on ONE dedicated high-priority thread (the "input
    /// thread"). Other threads only post it messages. That gives us three things:
    ///   - A slow tray menu or disk write can never delay a keystroke.
    ///   - No locks and no race conditions, because only one thread touches the state.
    ///   - Keys keep their order. The hook only DECIDES what to do and returns at once; the
    ///     synthetic keys are sent right after. Any key that arrives in between is held back and
    ///     replayed, so a fast typist cannot release Win halfway through the keys we are sending.
    ///
    /// Never call SendInput inside the hook itself: Windows is still waiting for our answer then,
    /// and another program's hook can stall the nested keys until Windows gives up on us (300 ms).
    ///
    /// The watchdog: if a keyboard hook ever answers too slowly, Windows removes it without
    /// telling the app. We therefore also listen to Raw Input, which reports that "a key event
    /// happened" independently of the hook. If Raw Input reports an event that the hook never
    /// saw, the hook is gone and we re-install it on the spot, normally on the Win key press
    /// itself, before the rest of the shortcut has even been typed.
    /// </summary>
    internal sealed class KeyboardHookEngine : IDisposable
    {
        // Private messages other threads post to the input thread.
        private const int MsgRepair = NativeMethods.WM_APP + 1;
        private const int MsgApplySettings = NativeMethods.WM_APP + 2;
        private const int MsgReset = NativeMethods.WM_APP + 3;
        private const int MsgQuit = NativeMethods.WM_APP + 4;
        private const int MsgRunShortcut = NativeMethods.WM_APP + 5;
        private const int MsgStepDesktops = NativeMethods.WM_APP + 6;

        private const int HotkeyIdPrevDesktop = 1; // Win + Shift + , (Win + <)
        private const int HotkeyIdNextDesktop = 2; // Win + Shift + . (Win + >)

        private static readonly UIntPtr RestoreTimerId = new UIntPtr(1);

        // How long Windows waits for a keyboard hook: 300 ms unless the PC's owner changed it.
        private const int DefaultHookTimeoutMs = 300;
        private const int MaxHookTimeoutMs = 1000;

        // While an administrator window is in front, Windows never calls our hook. Re-installing
        // cannot help then, so do not retry on every single keystroke.
        private const int MinRepairIntervalMs = 1000;

        // A key event that arrived while a shortcut was still being carried out.
        private struct HeldBackKey
        {
            public int Vk;
            public int ScanCode;
            public bool IsExtended;
            public bool IsDown;
        }

        private readonly AppConfig _config;
        private readonly AsyncLogger _logger;
        private readonly ShortcutLogic _logic;
        private readonly DesktopNavigator _navigator;

        // Keep a field reference to the delegate so the garbage collector never frees it
        // while Windows still holds a pointer to our callback.
        private readonly NativeMethods.LowLevelKeyboardProc _hookProc;

        // If our hook is only called this long after the key was pressed, Windows has already
        // given up on us and handled the key itself. Acting now would do the action twice.
        private readonly int _tooLateMs = ReadHookTimeoutMs();

        private readonly Thread _inputThread;
        private readonly ManualResetEvent _startupFinished = new ManualResetEvent(false);
        private volatile IntPtr _windowHandle = IntPtr.Zero;
        private volatile bool _disposed = false;

        // --- The fields below are only ever changed by the input thread ---
        private volatile IntPtr _hookId = IntPtr.Zero;
        private bool _busy = false; // From the moment a shortcut is recognised until its keys are sent
        private ShortcutAction _pendingAction;
        private int _pendingVk;
        private ModifierState _pendingModifiers;
        private readonly Queue<HeldBackKey> _heldBackKeys = new Queue<HeldBackKey>();
        private bool _animationsPaused = false;
        private int _lastHookEventTime = 0;
        private int _lastWatchdogRepairTime = 0;

        // Simple counters shown in the tray menu.
        private volatile int _switchCount = 0;
        private volatile int _repairCount = 0;

        public int LastHookError { get; private set; }
        public int SwitchCount { get { return _switchCount; } }
        public int RepairCount { get { return _repairCount; } }
        public bool IsHookInstalled { get { return _hookId != IntPtr.Zero; } }

        public KeyboardHookEngine(AppConfig config, AsyncLogger logger)
        {
            _config = config;
            _logger = logger;
            _logic = new ShortcutLogic(config);
            _logic.CanJump = DesktopNavigator.IsSupported();
            _navigator = new DesktopNavigator(logger, RequestStepDesktops);
            _hookProc = HookCallback;

            _inputThread = new Thread(InputThreadMain);
            _inputThread.IsBackground = true;
            _inputThread.Priority = ThreadPriority.Highest;
            _inputThread.Name = AppInfo.Name + "-Input";
        }

        // ====================================================================
        // Called from other threads (tray menu, session events, exit)
        // ====================================================================

        /// <summary>
        /// Starts the input thread. Returns false if Windows refuses the keyboard hook.
        /// </summary>
        public bool Start()
        {
            // Ensure app animations start in a clean "enabled" state.
            SetClientAreaAnimation(true, _config.ExplorerOnlyNotify);

            _inputThread.Start();
            _startupFinished.WaitOne();
            if (_logic.CanJump) _navigator.Start();
            return IsHookInstalled;
        }

        /// <summary>
        /// Re-installs the hook and hotkeys (tray menu, unlock).
        /// </summary>
        public void RequestRepair()
        {
            PostToInputThread(MsgRepair);
        }

        /// <summary>
        /// Call after changing Enabled or a shortcut setting.
        /// </summary>
        public void RequestApplySettings()
        {
            PostToInputThread(MsgApplySettings);
        }

        /// <summary>
        /// Releases anything we are holding down (used when the screen locks).
        /// </summary>
        public void RequestReset()
        {
            PostToInputThread(MsgReset);
        }

        // Called by the navigator when a desktop has no window to jump to. +2 = two to the right.
        private void RequestStepDesktops(int steps)
        {
            PostToInputThread(MsgStepDesktops, steps);
        }

        private void PostToInputThread(int message)
        {
            PostToInputThread(message, 0);
        }

        private void PostToInputThread(int message, int value)
        {
            IntPtr window = _windowHandle;
            if (window != IntPtr.Zero) NativeMethods.PostMessage(window, message, new IntPtr(value), IntPtr.Zero);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _navigator.Dispose();
            PostToInputThread(MsgQuit);
            if (_inputThread.IsAlive) _inputThread.Join(1000);

            SetClientAreaAnimation(true, _config.ExplorerOnlyNotify);
        }

        // ====================================================================
        // Input thread: start-up, message loop, shutdown
        // ====================================================================

        // An invisible window that receives messages for the input thread.
        private sealed class InputWindow : NativeWindow
        {
            private readonly KeyboardHookEngine _engine;

            public InputWindow(KeyboardHookEngine engine)
            {
                _engine = engine;
                CreateParams cp = new CreateParams();
                cp.Caption = AppInfo.Name + "_InputWnd";
                CreateHandle(cp);
            }

            protected override void WndProc(ref Message m)
            {
                _engine.HandleMessage(m.Msg, m.WParam.ToInt64(), m.LParam);
                base.WndProc(ref m);
            }
        }

        private void InputThreadMain()
        {
            InputWindow window = null;
            try
            {
                window = new InputWindow(this);
                bool watchdogOk = NativeMethods.ListenForKeyboardActivity(window.Handle);

                // Right after sign-in Windows can briefly refuse the hook, so try a few times.
                for (int attempt = 0; attempt < 10 && !InstallHook(); attempt++)
                {
                    Thread.Sleep(500);
                }

                _windowHandle = window.Handle;
                RegisterFallbackHotkeys();
                _logger.Info("Input thread ready: hook=" + IsHookInstalled + " watchdog=" + watchdogOk);
            }
            finally
            {
                _startupFinished.Set();
            }

            // GetMessage sleeps until something happens (0% CPU). Windows also calls our
            // keyboard hook from inside this wait.
            NativeMethods.MSG msg;
            while (NativeMethods.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
            {
                NativeMethods.DispatchMessage(ref msg);
            }

            ResetTransientState();
            UninstallHook();
            UnregisterFallbackHotkeys();
            _windowHandle = IntPtr.Zero;
            window.DestroyHandle();
        }

        private void HandleMessage(int message, long wParam, IntPtr lParam)
        {
            switch (message)
            {
                case NativeMethods.WM_INPUT:
                    CheckHookIsAlive(NativeMethods.GetMessageTime(), lParam);
                    break;

                case NativeMethods.WM_HOTKEY:
                    OnFallbackHotkey((int)wParam);
                    break;

                case NativeMethods.WM_TIMER:
                    RestoreAnimationsNow();
                    break;

                case NativeMethods.WM_POWERBROADCAST:
                    if (wParam == NativeMethods.PBT_APMRESUMEAUTOMATIC || wParam == NativeMethods.PBT_APMRESUMESUSPEND)
                    {
                        RepairHook("wake from sleep");
                    }
                    break;

                case MsgRunShortcut:
                    RunPendingShortcut();
                    break;

                case MsgStepDesktops:
                    StepDesktops((int)wParam);
                    break;

                case MsgRepair:
                    RepairHook("requested");
                    RegisterFallbackHotkeys();
                    break;

                case MsgApplySettings:
                    ResetTransientState();
                    RegisterFallbackHotkeys();
                    break;

                case MsgReset:
                    ResetTransientState();
                    break;

                case MsgQuit:
                    NativeMethods.PostQuitMessage(0);
                    break;
            }
        }

        // ====================================================================
        // Hook installation and the watchdog that keeps it alive
        // ====================================================================

        private bool InstallHook()
        {
            _hookId = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_KEYBOARD_LL, _hookProc, NativeMethods.GetModuleHandle(null), 0);

            if (_hookId == IntPtr.Zero)
            {
                LastHookError = Marshal.GetLastWin32Error();
                _logger.Info("SetWindowsHookEx FAILED err=" + LastHookError);
                return false;
            }

            // Start the watchdog fresh: only events after this moment count as missed.
            _lastHookEventTime = Environment.TickCount;
            return true;
        }

        // Only reads the setting. The app never changes it.
        private static int ReadHookTimeoutMs()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", false))
                {
                    int value;
                    object raw = (key == null) ? null : key.GetValue("LowLevelHooksTimeout");
                    if (raw != null && int.TryParse(raw.ToString(), out value) && value > 0)
                    {
                        return Math.Min(value, MaxHookTimeoutMs);
                    }
                }
            }
            catch { }
            return DefaultHookTimeoutMs;
        }

        private void UninstallHook()
        {
            if (_hookId == IntPtr.Zero) return;
            NativeMethods.UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }

        private void RepairHook(string reason)
        {
            ResetTransientState();
            UninstallHook();
            bool ok = InstallHook();
            if (_logger.Enabled) _logger.Info("Hook re-installed (" + reason + ") ok=" + ok);
        }

        /// <summary>
        /// The watchdog. Windows calls the hook first and reports the same event to Raw Input
        /// afterwards, with an identical timestamp. A Raw Input event that is newer than the last
        /// hook event therefore proves that the hook was skipped.
        /// Only the time is compared; which key was pressed is never read here.
        /// </summary>
        private void CheckHookIsAlive(int rawInputTime, IntPtr rawInput)
        {
            // "unchecked" keeps the subtraction correct when the tick counter wraps (every 49 days).
            int missedByMs = unchecked(rawInputTime - _lastHookEventTime);
            if (missedByMs <= 0) return;

            // Only now, when something looks wrong, check that it was a real key at all.
            if (!NativeMethods.IsRealKey(rawInput)) return;

            int now = Environment.TickCount;
            if (_repairCount > 0 && unchecked(now - _lastWatchdogRepairTime) < MinRepairIntervalMs) return;

            _lastWatchdogRepairTime = now;
            _repairCount++;
            RepairHook("watchdog: missed a key event, gap " + missedByMs + " ms");
        }

        // ====================================================================
        // Keyboard hook (must stay fast: no disk access, no waiting, no SendInput)
        // ====================================================================

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                try
                {
                    if (HandleKeyEvent(wParam.ToInt32(), lParam)) return (IntPtr)1; // 1 = hide this key
                }
                catch (Exception ex)
                {
                    _logger.Info("HookCallback ERROR: " + ex.Message);
                }
            }
            return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        // Returns true when the key was ours and must be hidden from other apps.
        private bool HandleKeyEvent(int message, IntPtr eventData)
        {
            int eventTime = Marshal.ReadInt32(eventData, NativeMethods.HookOffsetTime);
            _lastHookEventTime = eventTime; // Tells the watchdog the hook is alive

            // Skip only the keys we sent ourselves. Keys injected by other tools DO count:
            // after Win+C, PowerToys re-sends the next key you press while still holding Win.
            if (Marshal.ReadIntPtr(eventData, NativeMethods.HookOffsetExtraInfo) == NativeMethods.OwnInputTag)
            {
                return false;
            }

            if (unchecked(Environment.TickCount - eventTime) >= _tooLateMs)
            {
                // This might have been the Win release that should have let go of Alt.
                if (_logic.SwitcherOpen) RequestReset();
                return false;
            }

            int vk = Marshal.ReadInt32(eventData, NativeMethods.HookOffsetVkCode);
            bool isDown = (message == NativeMethods.WM_KEYDOWN || message == NativeMethods.WM_SYSKEYDOWN);

            if (_busy)
            {
                if (vk == NativeMethods.VK_PACKET) return false;

                HeldBackKey key;
                key.Vk = vk;
                key.ScanCode = Marshal.ReadInt32(eventData, NativeMethods.HookOffsetScanCode);
                key.IsExtended = (Marshal.ReadInt32(eventData, NativeMethods.HookOffsetFlags) & NativeMethods.LLKHF_EXTENDED) != 0;
                key.IsDown = isDown;
                _heldBackKeys.Enqueue(key);
                return true;
            }

            ModifierState held = ReadModifiers();
            ShortcutAction action = _logic.Decide(vk, isDown, NativeMethods.IsKeyDown(vk), held);
            if (action == ShortcutAction.PassThrough) return false;
            if (action == ShortcutAction.Swallow) return true;

            _busy = true;
            _pendingAction = action;
            _pendingVk = vk;
            _pendingModifiers = held;
            if (!NativeMethods.PostMessage(_windowHandle, MsgRunShortcut, IntPtr.Zero, IntPtr.Zero))
            {
                RunPendingShortcut(); // Practically impossible, but never leave the keyboard blocked.
            }
            return true;
        }

        // Runs immediately after the hook has returned.
        private void RunPendingShortcut()
        {
            if (_busy) RunHoldingBackKeys(delegate { Execute(_pendingAction, _pendingVk, _pendingModifiers); });
        }

        // Keys that arrive while "work" is sending its own keys are held back, then handled in order.
        private void RunHoldingBackKeys(Action work)
        {
            _busy = true;
            try
            {
                work();

                // Now treat the keys that arrived meanwhile as if they had only just been pressed.
                while (_heldBackKeys.Count > 0)
                {
                    HeldBackKey key = _heldBackKeys.Dequeue();
                    ModifierState held = ReadModifiers();
                    ShortcutAction action = _logic.Decide(key.Vk, key.IsDown, NativeMethods.IsKeyDown(key.Vk), held);
                    if (action == ShortcutAction.PassThrough)
                    {
                        NativeMethods.ReplayKey(key.Vk, key.ScanCode, key.IsExtended, !key.IsDown);
                    }
                    else
                    {
                        Execute(action, key.Vk, held);
                    }
                }
            }
            finally
            {
                _busy = false;
            }
        }

        private void Execute(ShortcutAction action, int vk, ModifierState held)
        {
            switch (action)
            {
                case ShortcutAction.SwitchLeft:
                    SwitchDesktop(NativeMethods.VK_LEFT, held, 1);
                    break;
                case ShortcutAction.SwitchRight:
                    SwitchDesktop(NativeMethods.VK_RIGHT, held, 1);
                    break;
                case ShortcutAction.JumpToDesktop:
                    PrepareJump();
                    _navigator.JumpTo(vk - NativeMethods.VK_1 + 1);
                    break;
                case ShortcutAction.JumpToLast:
                    PrepareJump();
                    _navigator.JumpToLast();
                    break;
                case ShortcutAction.OpenSwitcher:
                    Send("Win+Tab opened Alt+Tab", ShortcutLogic.BuildOpenSwitcherSequence(held));
                    break;
                case ShortcutAction.StepSwitcher:
                    Send("Alt+Tab next window", ShortcutLogic.BuildStepSwitcherSequence(held));
                    break;
                case ShortcutAction.CommitSwitcher:
                    Send("Win released, Alt+Tab committed", ShortcutLogic.BuildCommitSwitcherSequence());
                    break;
            }
        }

        // Always asks Windows for the live state, so a key release we never saw (UAC prompt,
        // Ctrl+Alt+Del, administrator window) can never leave a modifier jammed.
        private static ModifierState ReadModifiers()
        {
            ModifierState held;
            held.LeftWin = NativeMethods.IsKeyDown(NativeMethods.VK_LWIN);
            held.RightWin = NativeMethods.IsKeyDown(NativeMethods.VK_RWIN);
            held.Ctrl = NativeMethods.IsKeyDown(NativeMethods.VK_LCONTROL) || NativeMethods.IsKeyDown(NativeMethods.VK_RCONTROL);
            held.LeftAlt = NativeMethods.IsKeyDown(NativeMethods.VK_LMENU);
            held.RightAlt = NativeMethods.IsKeyDown(NativeMethods.VK_RMENU);
            held.LeftShift = NativeMethods.IsKeyDown(NativeMethods.VK_LSHIFT);
            held.RightShift = NativeMethods.IsKeyDown(NativeMethods.VK_RSHIFT);
            return held;
        }

        private uint Send(string description, KeyStep[] steps)
        {
            long started = Stopwatch.GetTimestamp();
            uint sent = NativeMethods.SendKeys(steps);
            if (_logger.Enabled)
            {
                double ms = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
                _logger.Info(string.Format("{0} sent={1}/{2} in {3:F1} ms", description, sent, steps.Length, ms));
            }
            return sent;
        }

        // ====================================================================
        // Fallback hotkeys (Win+Shift+, and Win+Shift+.)
        // ====================================================================

        // RegisterHotKey is handled by the Windows kernel and cannot time out. A healthy hook hides
        // these keys before the kernel looks at them, so WM_HOTKEY only ever arrives when the hook
        // missed the key. That is why nothing can fire twice.
        private void RegisterFallbackHotkeys()
        {
            UnregisterFallbackHotkeys();
            if (!_config.Enabled || !_config.EnableWinCommaPeriod) return;

            const uint modifiers = NativeMethods.MOD_WIN | NativeMethods.MOD_SHIFT;
            bool prevOk = NativeMethods.RegisterHotKey(_windowHandle, HotkeyIdPrevDesktop, modifiers, NativeMethods.VK_OEM_COMMA);
            bool nextOk = NativeMethods.RegisterHotKey(_windowHandle, HotkeyIdNextDesktop, modifiers, NativeMethods.VK_OEM_PERIOD);
            _logger.Info("Fallback hotkeys: Win+Shift+,=" + prevOk + " Win+Shift+.=" + nextOk);
        }

        private void UnregisterFallbackHotkeys()
        {
            NativeMethods.UnregisterHotKey(_windowHandle, HotkeyIdPrevDesktop);
            NativeMethods.UnregisterHotKey(_windowHandle, HotkeyIdNextDesktop);
        }

        private void OnFallbackHotkey(int hotkeyId)
        {
            _repairCount++;
            RepairHook("fallback hotkey: hook missed Win+Shift+,/.");
            StepDesktops(hotkeyId == HotkeyIdPrevDesktop ? -1 : 1);
        }

        // ====================================================================
        // Instant desktop switch & animation flag control
        // ====================================================================

        private void SwitchDesktop(int arrowVk, ModifierState held, int count)
        {
            PauseAnimations();
            Send(arrowVk == NativeMethods.VK_LEFT ? "Switch left" : "Switch right",
                ShortcutLogic.BuildSwitchSequence(arrowVk, held, count));
            _switchCount++;
            PauseAnimations(); // Restart the countdown, in case sending took a while
        }

        // A switch that was not started by the hook (fallback hotkey, or a jump to an empty desktop).
        private void StepDesktops(int steps)
        {
            RunPendingShortcut();
            RunHoldingBackKeys(delegate
            {
                SwitchDesktop(steps < 0 ? NativeMethods.VK_LEFT : NativeMethods.VK_RIGHT, ReadModifiers(), Math.Abs(steps));
            });
        }

        private void PrepareJump()
        {
            PauseAnimations();
            Send("Jump requested", ShortcutLogic.BuildUnusedKeyTap());
            _switchCount++;
        }

        // Turns the slide animation off and (re)starts the countdown that turns it on again.
        // Re-using the same timer ID restarts it, so rapid taps stay instant.
        private void PauseAnimations()
        {
            SetClientAreaAnimation(false, _config.ExplorerOnlyNotify);
            _animationsPaused = true;
            NativeMethods.SetTimer(_windowHandle, RestoreTimerId, (uint)_config.RestoreDelayMs, IntPtr.Zero);
        }

        private void RestoreAnimationsNow()
        {
            NativeMethods.KillTimer(_windowHandle, RestoreTimerId);
            if (!_animationsPaused) return;

            SetClientAreaAnimation(true, _config.ExplorerOnlyNotify);
            _animationsPaused = false;
        }

        // Forgets any half-finished shortcut, lets go of Alt if we were holding it, and turns
        // app animations back on.
        private void ResetTransientState()
        {
            RunPendingShortcut(); // Finish first, so nothing is sent after we have let go

            if (_logic.SwitcherOpen)
            {
                Send("Reset: released Alt", ShortcutLogic.BuildCommitSwitcherSequence());
            }
            _logic.Reset();
            RestoreAnimationsNow();
        }

        /// <summary>
        /// Updates Windows' live ClientAreaAnimation flag.
        /// Passing fWinIni = 0 is the key trick: it skips broadcasting WM_SETTINGCHANGE
        /// to browsers/AI apps/Outlook and avoids modifying the registry on disk.
        /// </summary>
        public static void SetClientAreaAnimation(bool enabled, bool explorerOnlyNotify)
        {
            NativeMethods.SystemParametersInfo(
                NativeMethods.SPI_SETCLIENTAREAANIMATION,
                0,
                enabled ? new IntPtr(1) : IntPtr.Zero,
                0);

            if (!explorerOnlyNotify) return;

            // Optional fallback: notify only Explorer's taskbar window, never HWND_BROADCAST.
            // SendNotifyMessage does not wait for Explorer, so it is safe inside the hook.
            IntPtr taskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (taskbar != IntPtr.Zero)
            {
                NativeMethods.SendNotifyMessage(
                    taskbar,
                    NativeMethods.WM_SETTINGCHANGE,
                    new UIntPtr(NativeMethods.SPI_SETCLIENTAREAANIMATION),
                    IntPtr.Zero);
            }
        }
    }
}
