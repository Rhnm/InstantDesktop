using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace InstantDesktop
{
    /// <summary>
    /// Remembers which desktop you were working on before the current one.
    /// Desktops you only pass through on the way to another one do not count.
    /// </summary>
    internal sealed class DesktopHistory
    {
        // Staying at least this long means you were using the desktop, not passing through.
        public const int SettleMs = 700;

        private int _arrivedAt;

        public Guid Current { get; private set; }
        public Guid Previous { get; private set; }

        public DesktopHistory(Guid current, int now)
        {
            Current = current;
            _arrivedAt = now;
        }

        public void Arrived(Guid desktop, int now)
        {
            if (desktop == Current) return;

            bool wasUsed = unchecked(now - _arrivedAt) >= SettleMs;
            if (wasUsed || desktop == Previous) Previous = Current;
            Current = desktop;
            _arrivedAt = now;
        }
    }

    /// <summary>
    /// Jumps straight to a numbered desktop, or back to the last one, in a single hop.
    ///
    /// Windows has no official "go to desktop 4" call. But when a window on another desktop is
    /// activated, Windows takes you to it. So we activate the window you used last on that
    /// desktop, which also puts the keyboard focus where you left it. If the desktop has no open
    /// window, we press Ctrl+Win+Arrow as many times as needed instead.
    ///
    /// Asking Explorer about windows can take a while when the PC is busy, so all of this runs on
    /// its own thread and never on the input thread.
    ///
    /// Note: the ORDER of the desktops is not available from any documented call. It is read (never
    /// written) from the registry value Explorer keeps for itself. If a Windows update ever
    /// removes that value, only the jump shortcuts turn themselves off.
    /// </summary>
    internal sealed class DesktopNavigator : IDisposable
    {
        private const string DesktopsKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops";
        private const int LastDesktop = 0;

        // The documented COM interface for virtual desktops (shobjidl_core.h).
        [ComImport, Guid("a5cd92ff-29be-454c-8d04-d82879fb3f1b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IVirtualDesktopManager
        {
            [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr window, out int isOnCurrent);
            [PreserveSig] int GetWindowDesktopId(IntPtr window, out Guid desktopId);
            [PreserveSig] int MoveWindowToDesktop(IntPtr window, ref Guid desktopId);
        }

        [ComImport, Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a")]
        private class VirtualDesktopManager { }

        private readonly AsyncLogger _logger;
        private readonly Action<int> _stepDesktops; // Fallback: +2 = two desktops to the right
        private readonly Thread _thread;
        private readonly AutoResetEvent _jumpRequested = new AutoResetEvent(false);
        private readonly AutoResetEvent _registryChanged = new AutoResetEvent(false);
        private volatile int _requestedDesktop;
        private volatile bool _disposed;

        public DesktopNavigator(AsyncLogger logger, Action<int> stepDesktops)
        {
            _logger = logger;
            _stepDesktops = stepDesktops;
            _thread = new Thread(ThreadMain);
            _thread.IsBackground = true;
            _thread.Priority = ThreadPriority.AboveNormal;
            _thread.Name = AppInfo.Name + "-Navigator";
        }

        /// <summary>
        /// True if this Windows version stores the desktop list where we expect it.
        /// </summary>
        public static bool IsSupported()
        {
            Guid current;
            List<Guid> desktops;
            return TryReadDesktops(out desktops, out current);
        }

        public void Start()
        {
            _thread.Start();
        }

        /// <summary>
        /// Goes to desktop 1, 2, 3, ... Returns at once; the jump happens on our own thread.
        /// </summary>
        public void JumpTo(int desktopNumber)
        {
            _requestedDesktop = desktopNumber;
            _jumpRequested.Set();
        }

        public void JumpToLast()
        {
            JumpTo(LastDesktop);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _jumpRequested.Set();
            if (_thread.IsAlive) _thread.Join(500);
        }

        // ====================================================================
        // Navigator thread
        // ====================================================================

        private void ThreadMain()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(DesktopsKeyPath, false))
                {
                    List<Guid> desktops;
                    Guid current;
                    if (key == null || !TryReadDesktops(out desktops, out current)) return;

                    DesktopHistory history = new DesktopHistory(current, Environment.TickCount);
                    WaitHandle[] signals = { _jumpRequested, _registryChanged };
                    WatchForChanges(key);

                    while (true)
                    {
                        int signal = WaitHandle.WaitAny(signals);
                        if (_disposed) return;

                        // Desktop changes made with the touchpad or taskbar are noticed here too.
                        if (signal == 1) WatchForChanges(key);
                        if (TryReadDesktops(out desktops, out current)) history.Arrived(current, Environment.TickCount);
                        if (signal == 0) Jump(desktops, history);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Info("Navigator stopped: " + ex);
            }
        }

        // Asks Windows to signal us once, the next time a value in this key changes.
        private void WatchForChanges(RegistryKey key)
        {
            NativeMethods.RegNotifyChangeKeyValue(
                key.Handle, false, NativeMethods.REG_NOTIFY_CHANGE_LAST_SET, _registryChanged.SafeWaitHandle, true);
        }

        private void Jump(List<Guid> desktops, DesktopHistory history)
        {
            int requested = _requestedDesktop;
            int from = desktops.IndexOf(history.Current);
            int to = (requested == LastDesktop) ? desktops.IndexOf(history.Previous) : requested - 1;
            if (from < 0 || to < 0 || to >= desktops.Count || to == from) return;

            IntPtr window = IntPtr.Zero;
            try
            {
                window = FindLastUsedWindow(desktops[to]);
            }
            catch (Exception ex)
            {
                // For example while Explorer is restarting. The arrow keys below still work.
                _logger.Info("Could not look for a window: " + ex.Message);
            }

            bool activated = window != IntPtr.Zero && NativeMethods.SetForegroundWindow(window);
            if (!activated) _stepDesktops(to - from);

            if (_logger.Enabled)
            {
                _logger.Info(string.Format("Jump {0}->{1} by {2}", from + 1, to + 1, activated ? "window" : "arrow keys"));
            }
        }

        // Windows lists windows from front to back, so the first match is the one used last.
        private static IntPtr FindLastUsedWindow(Guid desktop)
        {
            IntPtr best = IntPtr.Zero;
            IntPtr alwaysOnTop = IntPtr.Zero; // Always in front, so being first says nothing about use
            IVirtualDesktopManager manager = (IVirtualDesktopManager)new VirtualDesktopManager();
            try
            {
                NativeMethods.EnumWindows(delegate(IntPtr window, IntPtr unused)
                {
                    int style;
                    if (!IsNormalWindow(window, out style)) return true;

                    Guid windowDesktop;
                    if (manager.GetWindowDesktopId(window, out windowDesktop) != 0 || windowDesktop != desktop) return true;

                    if ((style & NativeMethods.WS_EX_TOPMOST) != 0)
                    {
                        if (alwaysOnTop == IntPtr.Zero) alwaysOnTop = window;
                        return true; // Keep looking
                    }
                    best = window;
                    return false; // Found it: stop
                }, IntPtr.Zero);
            }
            finally
            {
                Marshal.ReleaseComObject(manager);
            }
            return (best != IntPtr.Zero) ? best : alwaysOnTop;
        }

        // Skips hidden and minimized windows, floating toolbars, and windows that refuse the focus.
        private static bool IsNormalWindow(IntPtr window, out int style)
        {
            style = 0;
            if (!NativeMethods.IsWindowVisible(window) || NativeMethods.IsIconic(window)) return false;
            if (NativeMethods.GetWindowTextLength(window) == 0) return false;

            style = NativeMethods.GetWindowLong(window, NativeMethods.GWL_EXSTYLE);
            return (style & (NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE)) == 0;
        }

        // Explorer stores all desktop IDs back to back (16 bytes each), in the order you see them.
        private static bool TryReadDesktops(out List<Guid> desktops, out Guid current)
        {
            desktops = new List<Guid>();
            current = Guid.Empty;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(DesktopsKeyPath, false))
                {
                    if (key == null) return false;
                    byte[] ids = key.GetValue("VirtualDesktopIDs") as byte[];
                    byte[] currentId = key.GetValue("CurrentVirtualDesktop") as byte[];
                    if (ids == null || currentId == null || currentId.Length != 16) return false;

                    byte[] one = new byte[16];
                    for (int i = 0; i + 16 <= ids.Length; i += 16)
                    {
                        Array.Copy(ids, i, one, 0, 16);
                        desktops.Add(new Guid(one));
                    }
                    current = new Guid(currentId);
                    return desktops.Contains(current);
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
