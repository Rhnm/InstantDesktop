using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace InstantDesktop
{
    internal sealed class KeyboardHookEngine : IDisposable
    {
        private struct SwitchRequest
        {
            public int ArrowVk;
            public long EnqueuedTicks;
        }

        private readonly AppConfig _config;
        private readonly AsyncLogger _logger;
        private readonly NativeMethods.LowLevelKeyboardProc _hookProc;

        private readonly ConcurrentQueue<SwitchRequest> _switchQueue = new ConcurrentQueue<SwitchRequest>();
        private readonly AutoResetEvent _workerSignal = new AutoResetEvent(false);
        private readonly Thread _workerThread;
        private readonly object _animLock = new object();

        private volatile bool _disposed = false;
        private volatile bool _animationsSuppressed = false;
        private long _restoreAtTicks = 0;

        private IntPtr _hookId = IntPtr.Zero;

        // Physical modifier tracking (independent of synthetic key releases)
        private bool _lWinDown = false;
        private bool _rWinDown = false;
        private bool _lCtrlDown = false;
        private bool _rCtrlDown = false;
        private bool _lShiftDown = false;
        private bool _rShiftDown = false;
        private bool _lAltDown = false;
        private bool _rAltDown = false;

        // Chord state
        private bool _winTabActive = false;
        private bool _suppressTabUp = false;
        private bool _suppressLeftUp = false;
        private bool _suppressRightUp = false;
        private bool _suppressCommaUp = false;
        private bool _suppressPeriodUp = false;

        private int _switchCount = 0;
        public event Action<int> SwitchCountChanged;

        public int SwitchCount
        {
            get { return _switchCount; }
        }

        public bool IsHookInstalled
        {
            get { return _hookId != IntPtr.Zero; }
        }

        public int LastHookError { get; private set; }

        public KeyboardHookEngine(AppConfig config, AsyncLogger logger)
        {
            _config = config;
            _logger = logger;
            _hookProc = HookCallback;

            _workerThread = new Thread(WorkerLoop);
            _workerThread.IsBackground = true;
            _workerThread.Priority = ThreadPriority.AboveNormal;
            _workerThread.Name = "InstantDesktop-Dispatcher";
            _workerThread.Start();
        }

        public bool Start()
        {
            if (_hookId != IntPtr.Zero) return true;

            SetClientAreaAnimation(true, _config.ExplorerOnlyNotify);

            using (Process curProcess = Process.GetCurrentProcess())
            using (ProcessModule curModule = curProcess.MainModule)
            {
                _hookId = NativeMethods.SetWindowsHookEx(
                    NativeMethods.WH_KEYBOARD_LL,
                    _hookProc,
                    NativeMethods.GetModuleHandle(curModule.ModuleName),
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

        public void ResetTransientState()
        {
            _lWinDown = false;
            _rWinDown = false;
            _lCtrlDown = false;
            _rCtrlDown = false;
            _lShiftDown = false;
            _rShiftDown = false;
            _lAltDown = false;
            _rAltDown = false;
            _suppressTabUp = false;
            _suppressLeftUp = false;
            _suppressRightUp = false;
            _suppressCommaUp = false;
            _suppressPeriodUp = false;

            ReleaseWinTabIfActive();
            RestoreAnimationsNow();
        }

        private void ReleaseWinTabIfActive()
        {
            if (_winTabActive)
            {
                _winTabActive = false;
                NativeMethods.INPUT[] release = new[]
                {
                    NativeMethods.CreateKeyInput(NativeMethods.VK_LMENU, false, true)
                };
                NativeMethods.SendInput((uint)release.Length, release, NativeMethods.InputSize);
                _logger.Info("Released virtual Alt from Win+Tab state");
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode < 0)
            {
                return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
            }

            NativeMethods.KBDLLHOOKSTRUCT kb =
                (NativeMethods.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(NativeMethods.KBDLLHOOKSTRUCT));

            // Always ignore synthetic inputs to avoid recursion
            if ((kb.flags & NativeMethods.LLKHF_INJECTED) != 0)
            {
                return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
            }

            int msg = wParam.ToInt32();
            bool isDown = (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN);
            bool isUp = (msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP);
            int vk = (int)kb.vkCode;

            // Always track physical modifier states accurately even while paused
            if (UpdateModifierState(vk, isDown, isUp))
            {
                if (_config.Enabled && (vk == NativeMethods.VK_LWIN || vk == NativeMethods.VK_RWIN))
                {
                    if (isDown && _winTabActive)
                    {
                        return (IntPtr)1; // swallow Win key-repeat while Alt+Tab overlay is open
                    }
                    if (isUp && _winTabActive && !_lWinDown && !_rWinDown)
                    {
                        _winTabActive = false;
                        NativeMethods.INPUT[] release = new[]
                        {
                            NativeMethods.CreateKeyInput(NativeMethods.VK_LMENU, false, true)
                        };
                        NativeMethods.SendInput((uint)release.Length, release, NativeMethods.InputSize);
                        _logger.Info("Win released -> committed Alt+Tab");
                        return (IntPtr)1;
                    }
                }
                return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
            }

            if (!_config.Enabled)
            {
                return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
            }

            bool anyWin = _lWinDown || _rWinDown;
            bool anyCtrl = _lCtrlDown || _rCtrlDown;
            bool anyAlt = _lAltDown || _rAltDown;
            bool anyShift = _lShiftDown || _rShiftDown;

            // 1. macOS-style Win+Tab / Win+Shift+Tab -> native Alt+Tab (physical Alt+Tab stays untouched)
            if (_config.EnableWinTabAsAltTab && vk == NativeMethods.VK_TAB)
            {
                if (isDown)
                {
                    if (_winTabActive)
                    {
                        _suppressTabUp = true;
                        NativeMethods.INPUT[] step = new[]
                        {
                            NativeMethods.CreateKeyInput(NativeMethods.VK_TAB, false, false),
                            NativeMethods.CreateKeyInput(NativeMethods.VK_TAB, false, true)
                        };
                        NativeMethods.SendInput((uint)step.Length, step, NativeMethods.InputSize);
                        return (IntPtr)1;
                    }

                    if (anyWin && !anyCtrl && !anyAlt)
                    {
                        _winTabActive = true;
                        _suppressTabUp = true;
                        List<NativeMethods.INPUT> batch = new List<NativeMethods.INPUT>(5);
                        // Hold Alt BEFORE releasing Win so Windows treats Win as a chord (no Start Menu flash)
                        batch.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LMENU, false, false));
                        if (_lWinDown) batch.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LWIN, true, true));
                        if (_rWinDown) batch.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_RWIN, true, true));
                        batch.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_TAB, false, false));
                        batch.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_TAB, false, true));
                        uint sent = NativeMethods.SendInput((uint)batch.Count, batch.ToArray(), NativeMethods.InputSize);
                        _logger.Info("Win+Tab -> Alt+Tab sent=" + sent + "/" + batch.Count);
                        return (IntPtr)1;
                    }
                }
                else if (isUp && _suppressTabUp)
                {
                    _suppressTabUp = false;
                    return (IntPtr)1;
                }
                return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
            }

            // 2. Instant Virtual Desktop switching (ignore while Alt+Tab switcher is active)
            if (!_winTabActive)
            {
                bool isLeft = (vk == NativeMethods.VK_LEFT);
                bool isRight = (vk == NativeMethods.VK_RIGHT);
                bool isComma = (vk == NativeMethods.VK_OEM_COMMA);
                bool isPeriod = (vk == NativeMethods.VK_OEM_PERIOD);

                if (isDown)
                {
                    if (_config.EnableCtrlWinArrows && (isLeft || isRight) && anyCtrl && anyWin && !anyAlt)
                    {
                        if (isLeft) _suppressLeftUp = true;
                        else _suppressRightUp = true;
                        EnqueueSwitch(vk);
                        return (IntPtr)1;
                    }

                    if (_config.EnableWinCommaPeriod && (isComma || isPeriod) && anyWin && !anyCtrl && !anyAlt)
                    {
                        if (_config.AllowUnshiftedCommaPeriod || anyShift)
                        {
                            if (isComma) _suppressCommaUp = true;
                            else _suppressPeriodUp = true;
                            EnqueueSwitch(isComma ? NativeMethods.VK_LEFT : NativeMethods.VK_RIGHT);
                            return (IntPtr)1;
                        }
                    }
                }
                else if (isUp)
                {
                    if (isLeft && _suppressLeftUp) { _suppressLeftUp = false; return (IntPtr)1; }
                    if (isRight && _suppressRightUp) { _suppressRightUp = false; return (IntPtr)1; }
                    if (isComma && _suppressCommaUp) { _suppressCommaUp = false; return (IntPtr)1; }
                    if (isPeriod && _suppressPeriodUp) { _suppressPeriodUp = false; return (IntPtr)1; }
                }
            }

            return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private bool UpdateModifierState(int vk, bool isDown, bool isUp)
        {
            if (!isDown && !isUp) return false;
            switch (vk)
            {
                case NativeMethods.VK_LWIN: _lWinDown = isDown; return true;
                case NativeMethods.VK_RWIN: _rWinDown = isDown; return true;
                case NativeMethods.VK_LCONTROL: _lCtrlDown = isDown; return true;
                case NativeMethods.VK_RCONTROL: _rCtrlDown = isDown; return true;
                case NativeMethods.VK_LSHIFT: _lShiftDown = isDown; return true;
                case NativeMethods.VK_RSHIFT: _rShiftDown = isDown; return true;
                case NativeMethods.VK_LMENU: _lAltDown = isDown; return true;
                case NativeMethods.VK_RMENU: _rAltDown = isDown; return true;
                default: return false;
            }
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

        private void WorkerLoop()
        {
            while (!_disposed)
            {
                int waitMs = Timeout.Infinite;
                if (_animationsSuppressed)
                {
                    long remainingTicks = Interlocked.Read(ref _restoreAtTicks) - Stopwatch.GetTimestamp();
                    if (remainingTicks <= 0)
                    {
                        RestoreAnimationsNow();
                        waitMs = Timeout.Infinite;
                    }
                    else
                    {
                        waitMs = (int)Math.Max(1, (remainingTicks * 1000) / Stopwatch.Frequency);
                    }
                }

                _workerSignal.WaitOne(waitMs);
                if (_disposed) break;

                SwitchRequest req;
                while (_switchQueue.TryDequeue(out req))
                {
                    ExecuteInstantSwitch(req);
                }
            }
        }

        private void ExecuteInstantSwitch(SwitchRequest req)
        {
            try
            {
                lock (_animLock)
                {
                    if (!_animationsSuppressed)
                    {
                        SetClientAreaAnimation(false, _config.ExplorerOnlyNotify);
                        _animationsSuppressed = true;
                    }
                    long delayTicks = ((long)_config.RestoreDelayMs * Stopwatch.Frequency) / 1000;
                    Interlocked.Exchange(ref _restoreAtTicks, Stopwatch.GetTimestamp() + delayTicks);
                }

                // Snapshot live keyboard modifiers for accurate chord synthesis
                bool ctrlDown = IsAsyncKeyDown(NativeMethods.VK_LCONTROL) || IsAsyncKeyDown(NativeMethods.VK_RCONTROL);
                bool winDown = IsAsyncKeyDown(NativeMethods.VK_LWIN) || IsAsyncKeyDown(NativeMethods.VK_RWIN);
                bool lShiftDown = IsAsyncKeyDown(NativeMethods.VK_LSHIFT);
                bool rShiftDown = IsAsyncKeyDown(NativeMethods.VK_RSHIFT);

                List<NativeMethods.INPUT> inputs = new List<NativeMethods.INPUT>(10);
                // Temporarily release Shift for Win+Shift+, / Win+Shift+. so Explorer receives Ctrl+Win+Arrow
                if (lShiftDown) inputs.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LSHIFT, false, true));
                if (rShiftDown) inputs.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_RSHIFT, false, true));
                if (!ctrlDown) inputs.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LCONTROL, false, false));
                if (!winDown) inputs.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LWIN, true, false));
                inputs.Add(NativeMethods.CreateKeyInput((ushort)req.ArrowVk, true, false));
                inputs.Add(NativeMethods.CreateKeyInput((ushort)req.ArrowVk, true, true));
                if (!winDown) inputs.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LWIN, true, true));
                if (!ctrlDown) inputs.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LCONTROL, false, true));
                if (rShiftDown) inputs.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_RSHIFT, false, false));
                if (lShiftDown) inputs.Add(NativeMethods.CreateKeyInput(NativeMethods.VK_LSHIFT, false, false));

                uint sent = NativeMethods.SendInput((uint)inputs.Count, inputs.ToArray(), NativeMethods.InputSize);
                int count = Interlocked.Increment(ref _switchCount);

                if (_logger.Enabled)
                {
                    double latencyMs = ((Stopwatch.GetTimestamp() - req.EnqueuedTicks) * 1000.0) / Stopwatch.Frequency;
                    _logger.Info(string.Format("Switch vk={0} sent={1}/{2} latency={3:F2}ms", req.ArrowVk, sent, inputs.Count, latencyMs));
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

        private static bool IsAsyncKeyDown(int vk)
        {
            return (NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        public void RestoreAnimationsNow()
        {
            lock (_animLock)
            {
                if (_animationsSuppressed)
                {
                    SetClientAreaAnimation(true, _config.ExplorerOnlyNotify);
                    _animationsSuppressed = false;
                }
            }
        }

        public static void SetClientAreaAnimation(bool enabled, bool explorerOnlyNotify)
        {
            // fWinIni = 0 prevents broadcasting WM_SETTINGCHANGE to browsers/AI apps/Outlook
            // and leaves UserPreferencesMask on disk untouched.
            NativeMethods.SystemParametersInfo(
                NativeMethods.SPI_SETCLIENTAREAANIMATION,
                0,
                enabled ? new IntPtr(1) : IntPtr.Zero,
                0);

            if (explorerOnlyNotify)
            {
                IntPtr tray = NativeMethods.FindWindow("Shell_TrayWnd", null);
                if (tray != IntPtr.Zero)
                {
                    UIntPtr result;
                    NativeMethods.SendMessageTimeout(
                        tray,
                        NativeMethods.WM_SETTINGCHANGE,
                        new UIntPtr(NativeMethods.SPI_SETCLIENTAREAANIMATION),
                        null,
                        NativeMethods.SMTO_ABORTIFHUNG,
                        100,
                        out result);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _workerSignal.Set();

            try
            {
                _workerThread.Join(500);
            }
            catch { }

            ResetTransientState();
            SetClientAreaAnimation(true, _config.ExplorerOnlyNotify);

            if (_hookId != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }

            _workerSignal.Dispose();
        }
    }
}
