using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace InstantDesktop
{
    /// <summary>
    /// Core keyboard engine that provides two features using only documented Win32 APIs:
    ///   1. Instant Virtual Desktop switching (Ctrl+Win+Arrows and Win+&lt;/&gt;) by
    ///      silently pausing Windows' ClientAreaAnimation flag only during the switch,
    ///      so browsers and Electron apps never receive prefers-reduced-motion: reduce.
    ///   2. macOS-style Win+Tab (and Win+Shift+Tab) mapped to the native Alt+Tab overlay
    ///      while keeping physical Alt+Tab untouched.
    /// </summary>
    internal sealed class KeyboardHookEngine : IDisposable
    {
        // A pending desktop switch queued from the hook callback to the worker thread.
        private struct SwitchRequest
        {
            public int ArrowVk;
            public long EnqueuedTicks;
        }

        // Snapshot of currently held modifier keys for one hook event.
        private struct ModifierState
        {
            public bool Win;
            public bool Ctrl;
            public bool Alt;
            public bool Shift;
        }

        private readonly AppConfig _config;
        private readonly AsyncLogger _logger;

        // Keep a field reference to the delegate so the garbage collector never frees it
        // while Windows still holds a pointer to our callback.
        private readonly NativeMethods.LowLevelKeyboardProc _hookProc;

        private readonly ConcurrentQueue<SwitchRequest> _switchQueue = new ConcurrentQueue<SwitchRequest>();
        private readonly AutoResetEvent _workerSignal = new AutoResetEvent(false);
        private readonly Thread _workerThread;
        private readonly object _animationLock = new object();

        private volatile bool _disposed = false;
        private volatile bool _animationsSuppressed = false;
        private long _restoreAtTicks = 0;

        private IntPtr _hookId = IntPtr.Zero;

        // We only track physical Win keys manually because Win+Tab sends a synthetic
        // Win-up event while the user is still physically holding Win.
        // Ctrl, Alt, and Shift are always read live via GetAsyncKeyState so a missed
        // keyup (UAC prompt, Ctrl+Alt+Del, elevated app) can never jam shortcuts.
        private bool _lWinDown = false;
        private bool _rWinDown = false;

        // Tracks whether we are currently inside a Win+Tab -> Alt+Tab hold session.
        private bool _winTabActive = false;

        // Remember keys whose keydown we swallowed so we also swallow their matching keyup.
        private bool _suppressTabUp = false;
        private bool _suppressLeftUp = false;
        private bool _suppressRightUp = false;
        private bool _suppressCommaUp = false;
        private bool _suppressPeriodUp = false;

        private int _switchCount = 0;

        public event Action<int> SwitchCountChanged;
        public int LastHookError { get; private set; }

        // True when Win+Shift+, and Win+Shift+. are handled by kernel RegisterHotKey
        // (immune to LowLevelHooksTimeout even when RAM is nearly full).
        public bool KernelHotkeysActive { get; set; }

        public KeyboardHookEngine(AppConfig config, AsyncLogger logger)
        {
            _config = config;
            _logger = logger;
            _hookProc = HookCallback;

            // Run desktop switches on a dedicated AboveNormal thread so the Windows
            // keyboard hook returns in microseconds and rapid taps feel instantaneous.
            _workerThread = new Thread(WorkerLoop);
            _workerThread.IsBackground = true;
            _workerThread.Priority = ThreadPriority.AboveNormal;
            _workerThread.Name = AppInfo.Name + "-Dispatcher";
            _workerThread.Start();
        }

        /// <summary>
        /// Installs the global low-level keyboard hook. Returns false if Windows refuses it.
        /// </summary>
        public bool Start()
        {
            if (_hookId != IntPtr.Zero) return true;

            // Ensure app animations start in a clean "enabled" state.
            SetClientAreaAnimation(true, _config.ExplorerOnlyNotify);

            using (Process currentProcess = Process.GetCurrentProcess())
            using (ProcessModule currentModule = currentProcess.MainModule)
            {
                _hookId = NativeMethods.SetWindowsHookEx(
                    NativeMethods.WH_KEYBOARD_LL,
                    _hookProc,
                    NativeMethods.GetModuleHandle(currentModule.ModuleName),
                    0);
            }

            if (_hookId == IntPtr.Zero)
            {
                LastHookError = Marshal.GetLastWin32Error();
                _logger.Info("SetWindowsHookEx FAILED err=" + LastHookError);
                return false;
            }

            _logger.Info("SetWindowsHookEx OK hookId=" + _hookId + " INPUT_SIZE=" + NativeMethods.InputSize);
            return true;
        }

        /// <summary>
        /// Triggers an instant desktop switch from a kernel-registered WM_HOTKEY message.
        /// Used for Win+Shift+, and Win+Shift+. so they keep working even if Windows drops
        /// the low-level keyboard hook under heavy RAM/disk pressure.
        /// </summary>
        public void TriggerSwitchFromHotkey(int arrowVk)
        {
            if (!_config.Enabled || !_config.EnableWinCommaPeriod || _winTabActive) return;
            if (_logger.Enabled) _logger.Info("WM_HOTKEY switch vk=" + arrowVk);
            EnqueueSwitch(arrowVk);
        }

        /// <summary>
        /// Re-installs the keyboard hook (called after wake from sleep or via tray menu).
        /// </summary>
        public bool RestartHook()
        {
            ResetTransientState();
            UninstallHook();
            bool ok = Start();
            _logger.Info("RestartHook ok=" + ok);
            return ok;
        }

        /// <summary>
        /// Clears any in-flight chord state, releases virtual Alt if held,
        /// and immediately restores Windows' ClientAreaAnimation flag.
        /// </summary>
        public void ResetTransientState()
        {
            _lWinDown = false;
            _rWinDown = false;
            _suppressTabUp = false;
            _suppressLeftUp = false;
            _suppressRightUp = false;
            _suppressCommaUp = false;
            _suppressPeriodUp = false;

            CommitWinTabIfActive("ResetTransientState");
            RestoreAnimationsNow();
        }

        // ====================================================================
        // Keyboard hook router (must stay fast and non-blocking)
        // ====================================================================

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode < 0)
            {
                return PassThrough(nCode, wParam, lParam);
            }

            NativeMethods.KBDLLHOOKSTRUCT keyEvent =
                (NativeMethods.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(NativeMethods.KBDLLHOOKSTRUCT));

            // Always ignore software-injected keys so we never react to our own SendInput calls.
            if ((keyEvent.flags & NativeMethods.LLKHF_INJECTED) != 0)
            {
                return PassThrough(nCode, wParam, lParam);
            }

            int msg = wParam.ToInt32();
            bool isDown = (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN);
            bool isUp = (msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP);
            int vk = (int)keyEvent.vkCode;

            // Step 1: Track physical Win press/release and commit Win+Tab on Win release.
            if (vk == NativeMethods.VK_LWIN || vk == NativeMethods.VK_RWIN)
            {
                return HandleWinKey(vk, isDown, isUp, nCode, wParam, lParam);
            }

            if (!_config.Enabled)
            {
                return PassThrough(nCode, wParam, lParam);
            }

            // Step 2: Read live modifier state for this event.
            ModifierState mods = ReadModifiers();

            // Step 3: Handle macOS-style Win+Tab -> Alt+Tab.
            if (_config.EnableWinTabAsAltTab && vk == NativeMethods.VK_TAB)
            {
                return HandleTabKey(isDown, isUp, mods, nCode, wParam, lParam);
            }

            // Step 4: Handle instant desktop switching (skip while Alt+Tab overlay is open).
            if (!_winTabActive && HandleDesktopSwitchKey(vk, isDown, isUp, mods))
            {
                return (IntPtr)1; // Swallowed: we handled this key ourselves.
            }

            return PassThrough(nCode, wParam, lParam);
        }

        private IntPtr PassThrough(int nCode, IntPtr wParam, IntPtr lParam)
        {
            return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private ModifierState ReadModifiers()
        {
            bool liveLWin = NativeMethods.IsKeyDown(NativeMethods.VK_LWIN);
            bool liveRWin = NativeMethods.IsKeyDown(NativeMethods.VK_RWIN);

            // When not in Win+Tab mode, refresh our Win flags from Windows to self-heal
            // in case a Win keyup was ever lost across a UAC prompt or elevated window.
            if (!_winTabActive)
            {
                _lWinDown = liveLWin;
                _rWinDown = liveRWin;
            }

            ModifierState state;
            state.Win = _winTabActive ? (_lWinDown || _rWinDown) : (liveLWin || liveRWin);
            state.Ctrl = NativeMethods.IsKeyDown(NativeMethods.VK_LCONTROL) || NativeMethods.IsKeyDown(NativeMethods.VK_RCONTROL);
            state.Alt = NativeMethods.IsKeyDown(NativeMethods.VK_LMENU) || NativeMethods.IsKeyDown(NativeMethods.VK_RMENU);
            state.Shift = NativeMethods.IsKeyDown(NativeMethods.VK_LSHIFT) || NativeMethods.IsKeyDown(NativeMethods.VK_RSHIFT);
            return state;
        }

        private IntPtr HandleWinKey(int vk, bool isDown, bool isUp, int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (isDown)
            {
                if (vk == NativeMethods.VK_LWIN) _lWinDown = true;
                else _rWinDown = true;

                // While the Win+Tab overlay is open, swallow repeated Win keydown events
                // generated by holding the key down so Windows doesn't interrupt the switcher.
                if (_config.Enabled && _winTabActive)
                {
                    return (IntPtr)1;
                }
            }
            else if (isUp)
            {
                if (vk == NativeMethods.VK_LWIN) _lWinDown = false;
                else _rWinDown = false;

                // Releasing the last physical Win key commits the selected window in Alt+Tab.
                if (_config.Enabled && _winTabActive && !_lWinDown && !_rWinDown)
                {
                    CommitWinTabIfActive("Win released -> committed Alt+Tab");
                    return (IntPtr)1;
                }
            }

            return PassThrough(nCode, wParam, lParam);
        }

        // ====================================================================
        // Feature 1: macOS-style Win+Tab -> Alt+Tab (physical Alt+Tab unchanged)
        // ====================================================================

        private IntPtr HandleTabKey(bool isDown, bool isUp, ModifierState mods, int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (isDown)
            {
                // Already inside Win+Tab: tap Tab again (with Shift passing through for reverse).
                if (_winTabActive)
                {
                    _suppressTabUp = true;
                    StepWinTabSwitcher();
                    return (IntPtr)1;
                }

                // Starting a new Win+Tab session (ignore Ctrl+Win+Tab or Alt+Tab).
                if (mods.Win && !mods.Ctrl && !mods.Alt)
                {
                    _winTabActive = true;
                    _suppressTabUp = true;
                    StartWinTabSwitcher();
                    return (IntPtr)1;
                }
            }
            else if (isUp && _suppressTabUp)
            {
                _suppressTabUp = false;
                return (IntPtr)1;
            }

            return PassThrough(nCode, wParam, lParam);
        }

        private void StartWinTabSwitcher()
        {
            List<NativeMethods.INPUT> keys = new List<NativeMethods.INPUT>(5);

            // Press Alt BEFORE releasing Win so Windows treats Win as part of a chord
            // instead of popping open the Start Menu.
            keys.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LMENU, false, false));
            if (_lWinDown) keys.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LWIN, true, true));
            if (_rWinDown) keys.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_RWIN, true, true));
            keys.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_TAB, false, false));
            keys.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_TAB, false, true));

            uint sent = NativeMethods.SendKeys(keys.ToArray());
            if (_logger.Enabled) _logger.Info("Win+Tab -> Alt+Tab sent=" + sent + "/" + keys.Count);
        }

        private static void StepWinTabSwitcher()
        {
            NativeMethods.SendKeys(new[]
            {
                NativeMethods.CreateKeyInput(NativeMethods.VK_TAB, false, false),
                NativeMethods.CreateKeyInput(NativeMethods.VK_TAB, false, true)
            });
        }

        private void CommitWinTabIfActive(string logReason)
        {
            if (!_winTabActive) return;

            _winTabActive = false;
            NativeMethods.SendKeys(new[]
            {
                NativeMethods.CreateKeyInput(NativeMethods.VK_LMENU, false, true)
            });
            if (_logger.Enabled) _logger.Info(logReason);
        }

        // ====================================================================
        // Feature 2: Instant Virtual Desktop switching
        // ====================================================================

        /// <summary>
        /// Returns true when the key event belongs to one of our desktop-switching chords
        /// and has been swallowed/handled.
        /// </summary>
        private bool HandleDesktopSwitchKey(int vk, bool isDown, bool isUp, ModifierState mods)
        {
            bool isLeft = (vk == NativeMethods.VK_LEFT);
            bool isRight = (vk == NativeMethods.VK_RIGHT);
            bool isComma = (vk == NativeMethods.VK_OEM_COMMA);
            bool isPeriod = (vk == NativeMethods.VK_OEM_PERIOD);

            if (!isLeft && !isRight && !isComma && !isPeriod)
            {
                return false;
            }

            if (isDown)
            {
                // Native shortcut: Ctrl + Win + Left/Right
                if (_config.EnableCtrlWinArrows && (isLeft || isRight) && mods.Ctrl && mods.Win && !mods.Alt)
                {
                    if (isLeft) _suppressLeftUp = true;
                    else _suppressRightUp = true;

                    EnqueueSwitch(vk);
                    return true;
                }

                // Custom shortcut: Win + < / > (and optionally unshifted Win + , / .)
                if (_config.EnableWinCommaPeriod && (isComma || isPeriod) && mods.Win && !mods.Ctrl && !mods.Alt)
                {
                    // If kernel RegisterHotKey owns Win+Shift+, / Win+Shift+., let WM_HOTKEY handle
                    // shifted presses so we never fire twice.
                    if (mods.Shift && KernelHotkeysActive)
                    {
                        return false;
                    }

                    if (_config.AllowUnshiftedCommaPeriod || mods.Shift)
                    {
                        if (isComma) _suppressCommaUp = true;
                        else _suppressPeriodUp = true;

                        int directionArrow = isComma ? NativeMethods.VK_LEFT : NativeMethods.VK_RIGHT;
                        if (_logger.Enabled) _logger.Info("Intercepted Win+" + (isComma ? "Comma" : "Period") + " shift=" + mods.Shift);
                        EnqueueSwitch(directionArrow);
                        return true;
                    }
                }
            }
            else if (isUp)
            {
                if (isLeft && _suppressLeftUp) { _suppressLeftUp = false; return true; }
                if (isRight && _suppressRightUp) { _suppressRightUp = false; return true; }
                if (isComma && _suppressCommaUp) { _suppressCommaUp = false; return true; }
                if (isPeriod && _suppressPeriodUp) { _suppressPeriodUp = false; return true; }
            }

            return false;
        }

        private void EnqueueSwitch(int arrowVk)
        {
            _switchQueue.Enqueue(new SwitchRequest
            {
                ArrowVk = arrowVk,
                EnqueuedTicks = Stopwatch.GetTimestamp()
            });
            _workerSignal.Set();
        }

        // ====================================================================
        // Background dispatcher & animation flag control
        // ====================================================================

        private void WorkerLoop()
        {
            while (!_disposed)
            {
                int waitMs = ComputeWaitTimeoutMs();
                _workerSignal.WaitOne(waitMs);
                if (_disposed) break;

                SwitchRequest request;
                while (_switchQueue.TryDequeue(out request))
                {
                    ExecuteInstantSwitch(request);
                }
            }
        }

        // Sleeps indefinitely when idle (0% CPU). While animations are temporarily paused,
        // wakes up exactly when the restore delay expires.
        private int ComputeWaitTimeoutMs()
        {
            if (!_animationsSuppressed) return Timeout.Infinite;

            long remainingTicks = Interlocked.Read(ref _restoreAtTicks) - Stopwatch.GetTimestamp();
            if (remainingTicks <= 0)
            {
                RestoreAnimationsNow();
                return Timeout.Infinite;
            }

            return (int)Math.Max(1, (remainingTicks * 1000) / Stopwatch.Frequency);
        }

        private void ExecuteInstantSwitch(SwitchRequest request)
        {
            try
            {
                PauseAnimationsAndExtendTimer();

                NativeMethods.INPUT[] keys = BuildDesktopSwitchSequence(request.ArrowVk);
                uint sent = NativeMethods.SendKeys(keys);
                int count = Interlocked.Increment(ref _switchCount);

                if (_logger.Enabled)
                {
                    double latencyMs = ((Stopwatch.GetTimestamp() - request.EnqueuedTicks) * 1000.0) / Stopwatch.Frequency;
                    _logger.Info(string.Format("Switch vk={0} sent={1}/{2} latency={3:F2}ms",
                        request.ArrowVk, sent, keys.Length, latencyMs));
                }

                Action<int> handler = SwitchCountChanged;
                if (handler != null) handler(count);
            }
            catch (Exception ex)
            {
                _logger.Info("ExecuteInstantSwitch ERROR: " + ex.Message);
                RestoreAnimationsNow();
            }
        }

        private void PauseAnimationsAndExtendTimer()
        {
            lock (_animationLock)
            {
                if (!_animationsSuppressed)
                {
                    SetClientAreaAnimation(false, _config.ExplorerOnlyNotify);
                    _animationsSuppressed = true;
                }

                long delayTicks = ((long)_config.RestoreDelayMs * Stopwatch.Frequency) / 1000;
                Interlocked.Exchange(ref _restoreAtTicks, Stopwatch.GetTimestamp() + delayTicks);
            }
        }

        /// <summary>
        /// Builds the exact Ctrl + Win + Left/Right sequence expected by Windows.
        /// Any modifier already held by the user is reused, and Shift is briefly released
        /// so Win + Shift + , / . does not turn into Ctrl + Win + Shift + Arrow.
        /// </summary>
        private static NativeMethods.INPUT[] BuildDesktopSwitchSequence(int arrowVk)
        {
            bool ctrlDown = NativeMethods.IsKeyDown(NativeMethods.VK_LCONTROL) || NativeMethods.IsKeyDown(NativeMethods.VK_RCONTROL);
            bool winDown = NativeMethods.IsKeyDown(NativeMethods.VK_LWIN) || NativeMethods.IsKeyDown(NativeMethods.VK_RWIN);
            bool lShiftDown = NativeMethods.IsKeyDown(NativeMethods.VK_LSHIFT);
            bool rShiftDown = NativeMethods.IsKeyDown(NativeMethods.VK_RSHIFT);

            List<NativeMethods.INPUT> keys = new List<NativeMethods.INPUT>(10);

            if (lShiftDown) keys.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LSHIFT, false, true));
            if (rShiftDown) keys.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_RSHIFT, false, true));
            if (!ctrlDown) keys.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LCONTROL, false, false));
            if (!winDown) keys.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LWIN, true, false));

            keys.Add(NativeMethods.CreateKeyInput((ushort)arrowVk, true, false));
            keys.Add(NativeMethods.CreateKeyInput((ushort)arrowVk, true, true));

            if (!winDown) keys.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LWIN, true, true));
            if (!ctrlDown) keys.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LCONTROL, false, true));
            if (rShiftDown) keys.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_RSHIFT, false, false));
            if (lShiftDown) keys.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LSHIFT, false, false));

            return keys.ToArray();
        }

        public void RestoreAnimationsNow()
        {
            lock (_animationLock)
            {
                if (_animationsSuppressed)
                {
                    SetClientAreaAnimation(true, _config.ExplorerOnlyNotify);
                    _animationsSuppressed = false;
                }
            }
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

            // Optional fallback: notify only Explorer's taskbar window—never HWND_BROADCAST.
            IntPtr taskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (taskbar != IntPtr.Zero)
            {
                UIntPtr result;
                NativeMethods.SendMessageTimeout(
                    taskbar,
                    NativeMethods.WM_SETTINGCHANGE,
                    new UIntPtr(NativeMethods.SPI_SETCLIENTAREAANIMATION),
                    null,
                    NativeMethods.SMTO_ABORTIFHUNG,
                    100,
                    out result);
            }
        }

        private void UninstallHook()
        {
            if (_hookId != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;

            // 1. Stop new keyboard events from entering before shutting down the worker.
            UninstallHook();

            // 2. Wake and wait for the dispatcher thread to exit cleanly.
            _disposed = true;
            _workerSignal.Set();
            try
            {
                _workerThread.Join(500);
            }
            catch { }

            // 3. Guarantee no stuck synthetic keys and restore app animations.
            ResetTransientState();
            SetClientAreaAnimation(true, _config.ExplorerOnlyNotify);
            _workerSignal.Dispose();
        }
    }
}
