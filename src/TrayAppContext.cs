using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;

namespace InstantDesktop
{
    /// <summary>
    /// Manages the Windows system-tray icon, context menu, startup toggle,
    /// and system events (lock screen, wake from sleep, exit).
    /// Runs without showing any main window.
    /// </summary>
    internal sealed class TrayAppContext : ApplicationContext
    {
        private const int HotkeyIdPrevDesktop = 1; // Win + Shift + , (Win + <)
        private const int HotkeyIdNextDesktop = 2; // Win + Shift + . (Win + >)

        // Tiny invisible window that receives WM_HOTKEY (kernel-level, immune to hook timeouts)
        // and WM_POWERBROADCAST (catches Modern Standby wakes that SystemEvents can miss).
        private sealed class SystemMessageWindow : NativeWindow, IDisposable
        {
            private readonly Action<int> _onHotkey;
            private readonly Action _onResume;

            public SystemMessageWindow(Action<int> onHotkey, Action onResume)
            {
                _onHotkey = onHotkey;
                _onResume = onResume;
                CreateParams cp = new CreateParams();
                cp.Caption = AppInfo.Name + "_MsgWnd";
                CreateHandle(cp);
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == NativeMethods.WM_HOTKEY)
                {
                    _onHotkey(m.WParam.ToInt32());
                    return;
                }
                if (m.Msg == NativeMethods.WM_POWERBROADCAST)
                {
                    int powerEvent = m.WParam.ToInt32();
                    if (powerEvent == NativeMethods.PBT_APMRESUMEAUTOMATIC ||
                        powerEvent == NativeMethods.PBT_APMRESUMESUSPEND)
                    {
                        _onResume();
                    }
                }
                base.WndProc(ref m);
            }

            public void Dispose()
            {
                if (Handle != IntPtr.Zero)
                {
                    DestroyHandle();
                }
            }
        }

        private readonly AppConfig _config;
        private readonly AsyncLogger _logger;
        private readonly KeyboardHookEngine _engine;

        // Hidden control used solely to update the menu text safely on the UI thread.
        private readonly Control _uiThreadHandle;
        private readonly SystemMessageWindow _msgWindow;
        private readonly Timer _wakeRehookTimer;

        private readonly ContextMenuStrip _menu;
        private readonly NotifyIcon _trayIcon;
        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _enabledItem;
        private readonly ToolStripMenuItem _unshiftedItem;
        private readonly ToolStripMenuItem _startupItem;

        private readonly Icon _iconEnabled;
        private readonly Icon _iconPaused;
        private bool _cleanedUp = false;

        public TrayAppContext(AppConfig config, AsyncLogger logger, KeyboardHookEngine engine)
        {
            _config = config;
            _logger = logger;
            _engine = engine;

            // Accessing .Handle forces Win32 handle creation immediately on the UI thread.
            _uiThreadHandle = new Control();
            IntPtr unused = _uiThreadHandle.Handle;

            // Delay wake re-hook slightly so the system settles after Modern Standby resume.
            _wakeRehookTimer = new Timer { Interval = 2000 };
            _wakeRehookTimer.Tick += OnWakeRehookTick;

            _msgWindow = new SystemMessageWindow(OnKernelHotkey, ScheduleWakeRehook);
            SyncKernelHotkeys();

            _iconEnabled = BuildBadgeIcon(Color.FromArgb(0, 120, 212), true);
            _iconPaused = BuildBadgeIcon(Color.FromArgb(120, 120, 120), false);

            _menu = new ContextMenuStrip();
            _statusItem = new ToolStripMenuItem(FormatStatusText(0)) { Enabled = false };
            _menu.Items.Add(_statusItem);
            _menu.Items.Add(new ToolStripSeparator());

            _enabledItem = AddToggleItem("Enabled", _config.Enabled, OnToggleEnabled);
            AddToggleItem("Win+Tab as Alt+Tab (hold & cycle)", _config.EnableWinTabAsAltTab, delegate(bool isChecked)
            {
                _config.EnableWinTabAsAltTab = isChecked;
                if (!isChecked) _engine.ResetTransientState();
            });

            AddToggleItem("Win+</> cycles desktops", _config.EnableWinCommaPeriod, delegate(bool isChecked)
            {
                _config.EnableWinCommaPeriod = isChecked;
                _unshiftedItem.Enabled = isChecked;
                SyncKernelHotkeys();
            });

            _unshiftedItem = AddToggleItem("Also allow unshifted Win+, / Win+.", _config.AllowUnshiftedCommaPeriod, delegate(bool isChecked)
            {
                _config.AllowUnshiftedCommaPeriod = isChecked;
            });
            _unshiftedItem.Enabled = _config.EnableWinCommaPeriod;

            AddToggleItem("Explorer-only notify fallback", _config.ExplorerOnlyNotify, delegate(bool isChecked)
            {
                _config.ExplorerOnlyNotify = isChecked;
            });

            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(new ToolStripMenuItem("Repair hook now", null, OnRepairHook));
            _startupItem = AddManualToggleItem("Start with Windows", IsStartupEnabled(), OnToggleStartup);
            AddToggleItem("Debug logging (async)", _config.DebugLogging, delegate(bool isChecked)
            {
                _config.DebugLogging = isChecked;
                _logger.Enabled = isChecked;
            });
            _menu.Items.Add(new ToolStripMenuItem("Open config.ini", null, OnOpenConfig));
            _menu.Items.Add(new ToolStripMenuItem("Open debug log folder", null, OnOpenLogFolder));
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(new ToolStripMenuItem("Exit", null, OnExit));

            _trayIcon = new NotifyIcon
            {
                ContextMenuStrip = _menu,
                Visible = true
            };
            _trayIcon.DoubleClick += delegate { ToggleMenuItem(_enabledItem, OnToggleEnabled); };
            UpdateTrayAppearance();

            _engine.SwitchCountChanged += OnSwitchCountChanged;

            // Keep state safe across screen locks, sleep/wake, and sign-out.
            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.SessionEnding += OnSessionEnding;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            Application.ApplicationExit += OnApplicationExit;
        }

        // Creates a checkbox item that flips itself, saves config.ini, and runs your callback.
        private ToolStripMenuItem AddToggleItem(string label, bool initialValue, Action<bool> onChanged)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(label) { Checked = initialValue };
            item.Click += delegate
            {
                ToggleMenuItem(item, onChanged);
            };
            _menu.Items.Add(item);
            return item;
        }

        private void ToggleMenuItem(ToolStripMenuItem item, Action<bool> onChanged)
        {
            bool nextValue = !item.Checked;
            item.Checked = nextValue;
            onChanged(nextValue);
            _config.Save();
        }

        private ToolStripMenuItem AddManualToggleItem(string label, bool initialValue, EventHandler onClick)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(label, null, onClick) { Checked = initialValue };
            _menu.Items.Add(item);
            return item;
        }

        private void OnToggleEnabled(bool isEnabled)
        {
            _config.Enabled = isEnabled;
            UpdateTrayAppearance();
            SyncKernelHotkeys();
            if (!isEnabled) _engine.ResetTransientState();
        }

        private void OnKernelHotkey(int hotkeyId)
        {
            if (hotkeyId == HotkeyIdPrevDesktop)
            {
                _engine.TriggerSwitchFromHotkey(NativeMethods.VK_LEFT);
            }
            else if (hotkeyId == HotkeyIdNextDesktop)
            {
                _engine.TriggerSwitchFromHotkey(NativeMethods.VK_RIGHT);
            }
        }

        private void SyncKernelHotkeys()
        {
            NativeMethods.UnregisterHotKey(_msgWindow.Handle, HotkeyIdPrevDesktop);
            NativeMethods.UnregisterHotKey(_msgWindow.Handle, HotkeyIdNextDesktop);

            bool shouldRegister = _config.Enabled && _config.EnableWinCommaPeriod;
            if (!shouldRegister)
            {
                _engine.KernelHotkeysActive = false;
                return;
            }

            uint mods = NativeMethods.MOD_WIN | NativeMethods.MOD_SHIFT;
            bool okPrev = NativeMethods.RegisterHotKey(_msgWindow.Handle, HotkeyIdPrevDesktop, mods, (uint)NativeMethods.VK_OEM_COMMA);
            bool okNext = NativeMethods.RegisterHotKey(_msgWindow.Handle, HotkeyIdNextDesktop, mods, (uint)NativeMethods.VK_OEM_PERIOD);
            _engine.KernelHotkeysActive = okPrev && okNext;
            _logger.Info("KernelHotkeys Win+Shift+,=" + okPrev + " Win+Shift+.=" + okNext);
        }

        private void ScheduleWakeRehook()
        {
            _wakeRehookTimer.Stop();
            _wakeRehookTimer.Start();
        }

        private void OnWakeRehookTick(object sender, EventArgs e)
        {
            _wakeRehookTimer.Stop();
            RepairHookAndHotkeys("wake");
        }

        private void OnRepairHook(object sender, EventArgs e)
        {
            RepairHookAndHotkeys("manual");
        }

        private void RepairHookAndHotkeys(string reason)
        {
            bool ok = _engine.RestartHook();
            SyncKernelHotkeys();
            _logger.Info("RepairHookAndHotkeys reason=" + reason + " hookOk=" + ok + " kernelHotkeys=" + _engine.KernelHotkeysActive);
        }

        private void UpdateTrayAppearance()
        {
            _trayIcon.Icon = _config.Enabled ? _iconEnabled : _iconPaused;
            _trayIcon.Text = string.Format("{0} v{1} - {2}",
                AppInfo.Name,
                AppInfo.Version,
                _config.Enabled ? "Active" : "Paused");
        }

        private static string FormatStatusText(int switchCount)
        {
            return string.Format("{0} v{1} ({2} switches)", AppInfo.Name, AppInfo.Version, switchCount);
        }

        private void OnSwitchCountChanged(int count)
        {
            if (_cleanedUp || !_uiThreadHandle.IsHandleCreated) return;
            try
            {
                _uiThreadHandle.BeginInvoke((Action)delegate
                {
                    if (!_cleanedUp)
                    {
                        _statusItem.Text = FormatStatusText(count);
                    }
                });
            }
            catch { }
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            // Release any held synthetic modifier on lock screen, user switch, or RDP disconnect.
            _engine.ResetTransientState();
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                ScheduleWakeRehook();
            }
            else if (e.Mode == PowerModes.Suspend)
            {
                _wakeRehookTimer.Stop();
                _engine.ResetTransientState();
            }
        }

        private void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            Cleanup();
        }

        private void OnApplicationExit(object sender, EventArgs e)
        {
            Cleanup();
        }

        private void OnOpenConfig(object sender, EventArgs e)
        {
            try
            {
                _config.Save();
                Process.Start("notepad.exe", AppConfig.ConfigPath);
            }
            catch { }
        }

        private void OnOpenLogFolder(object sender, EventArgs e)
        {
            try
            {
                Directory.CreateDirectory(_logger.LogDirectory);
                Process.Start("explorer.exe", _logger.LogDirectory);
            }
            catch { }
        }

        private static bool IsStartupEnabled()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(AppInfo.RunKeyPath, false))
            {
                return key != null && key.GetValue(AppInfo.Name) != null;
            }
        }

        private void OnToggleStartup(object sender, EventArgs e)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(AppInfo.RunKeyPath, true))
            {
                if (key == null) return;

                if (IsStartupEnabled())
                {
                    key.DeleteValue(AppInfo.Name, false);
                    _startupItem.Checked = false;
                }
                else
                {
                    key.SetValue(AppInfo.Name, "\"" + Application.ExecutablePath + "\"");
                    _startupItem.Checked = true;
                }
            }
        }

        private void OnExit(object sender, EventArgs e)
        {
            Cleanup();
            ExitThread();
        }

        private void Cleanup()
        {
            if (_cleanedUp) return;
            _cleanedUp = true;

            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.SessionEnding -= OnSessionEnding;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            Application.ApplicationExit -= OnApplicationExit;
            _engine.SwitchCountChanged -= OnSwitchCountChanged;

            _wakeRehookTimer.Stop();
            _wakeRehookTimer.Dispose();
            NativeMethods.UnregisterHotKey(_msgWindow.Handle, HotkeyIdPrevDesktop);
            NativeMethods.UnregisterHotKey(_msgWindow.Handle, HotkeyIdNextDesktop);
            _msgWindow.Dispose();

            _engine.Dispose();

            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _menu.Dispose();
            _iconEnabled.Dispose();
            _iconPaused.Dispose();
            _uiThreadHandle.Dispose();
        }

        // Draws a tiny 16x16 arrow icon (blue when active, gray when paused).
        private static Icon BuildBadgeIcon(Color backgroundColor, bool isActive)
        {
            using (Bitmap bitmap = new Bitmap(16, 16))
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Transparent);
                using (SolidBrush brush = new SolidBrush(backgroundColor))
                {
                    graphics.FillRectangle(brush, 1, 1, 14, 14);
                }
                using (Pen pen = new Pen(Color.White, 1.5f))
                {
                    if (isActive)
                    {
                        graphics.DrawLine(pen, 4, 8, 12, 8);
                        graphics.DrawLine(pen, 9, 5, 12, 8);
                        graphics.DrawLine(pen, 9, 11, 12, 8);
                    }
                    else
                    {
                        graphics.DrawLine(pen, 5, 5, 5, 11);
                        graphics.DrawLine(pen, 10, 5, 10, 11);
                    }
                }

                // Clone owns its own handle so we can immediately free the temporary HICON.
                IntPtr iconHandle = bitmap.GetHicon();
                try
                {
                    return (Icon)Icon.FromHandle(iconHandle).Clone();
                }
                finally
                {
                    NativeMethods.DestroyIcon(iconHandle);
                }
            }
        }
    }
}
