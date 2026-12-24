using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace InstantDesktop
{
    /// <summary>
    /// Manages the Windows system-tray icon, context menu, startup toggle,
    /// and session events (lock screen, sign-out, exit).
    /// Runs without showing any main window. Keyboard work happens on the engine's own
    /// thread, so nothing in this file can slow down a shortcut.
    /// </summary>
    internal sealed class TrayAppContext : ApplicationContext
    {
        private readonly AppConfig _config;
        private readonly AsyncLogger _logger;
        private readonly KeyboardHookEngine _engine;

        // Hidden control used solely to hop from the "--quit" signal back to the UI thread.
        private readonly Control _uiThreadHandle;
        private readonly RegisteredWaitHandle _quitWait;

        private readonly ContextMenuStrip _menu;
        private readonly NotifyIcon _trayIcon;
        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _healthItem;
        private readonly ToolStripMenuItem _enabledItem;
        private readonly ToolStripMenuItem _unshiftedItem;
        private readonly ToolStripMenuItem _startupItem;

        private readonly Icon _iconEnabled;
        private readonly Icon _iconPaused;
        private bool _cleanedUp = false;

        public TrayAppContext(AppConfig config, AsyncLogger logger, KeyboardHookEngine engine, WaitHandle quitSignal)
        {
            _config = config;
            _logger = logger;
            _engine = engine;

            // Accessing .Handle forces Win32 handle creation immediately on the UI thread.
            _uiThreadHandle = new Control();
            IntPtr unused = _uiThreadHandle.Handle;

            _iconEnabled = BuildBadgeIcon(Color.FromArgb(0, 120, 212), true);
            _iconPaused = BuildBadgeIcon(Color.FromArgb(120, 120, 120), false);

            _menu = new ContextMenuStrip();
            _statusItem = new ToolStripMenuItem(AppInfo.Name) { Enabled = false };
            _healthItem = new ToolStripMenuItem("Shortcuts") { Enabled = false };
            _menu.Items.Add(_statusItem);
            _menu.Items.Add(_healthItem);
            _menu.Opening += delegate { RefreshStatusItems(); };
            RefreshStatusItems();
            _menu.Items.Add(new ToolStripSeparator());

            _enabledItem = AddToggleItem("Enabled", _config.Enabled, OnToggleEnabled);
            AddToggleItem("Win+Tab as Alt+Tab (hold & cycle)", _config.EnableWinTabAsAltTab, delegate(bool isChecked)
            {
                _config.EnableWinTabAsAltTab = isChecked;
                _engine.RequestApplySettings();
            });

            AddToggleItem("Win+</> cycles desktops", _config.EnableWinCommaPeriod, delegate(bool isChecked)
            {
                _config.EnableWinCommaPeriod = isChecked;
                _unshiftedItem.Enabled = isChecked;
                _engine.RequestApplySettings();
            });

            _unshiftedItem = AddToggleItem("Also allow unshifted Win+, / Win+.", _config.AllowUnshiftedCommaPeriod, delegate(bool isChecked)
            {
                _config.AllowUnshiftedCommaPeriod = isChecked;
            });
            _unshiftedItem.Enabled = _config.EnableWinCommaPeriod;

            AddToggleItem("Win+Alt+1..9 jumps to a desktop (Win+Alt+` = last)", _config.EnableDesktopJump, delegate(bool isChecked)
            {
                _config.EnableDesktopJump = isChecked;
            });

            AddToggleItem("Explorer-only notify fallback", _config.ExplorerOnlyNotify, delegate(bool isChecked)
            {
                _config.ExplorerOnlyNotify = isChecked;
            });

            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(new ToolStripMenuItem("Repair hook now", null, delegate { _engine.RequestRepair(); }));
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

            // Keep state safe across screen locks and sign-out. (The engine handles wake-up itself.)
            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.SessionEnding += OnSessionEnding;
            Application.ApplicationExit += OnApplicationExit;

            // "InstantDesktop.exe --quit" sets this signal from another process.
            _quitWait = ThreadPool.RegisterWaitForSingleObject(quitSignal, delegate
            {
                try { _uiThreadHandle.BeginInvoke((Action)delegate { OnExit(null, EventArgs.Empty); }); }
                catch (InvalidOperationException) { } // Already shutting down
            }, null, Timeout.Infinite, true);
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
            _engine.RequestApplySettings();
        }

        private void UpdateTrayAppearance()
        {
            _trayIcon.Icon = _config.Enabled ? _iconEnabled : _iconPaused;
            _trayIcon.Text = string.Format("{0} v{1} - {2}",
                AppInfo.Name,
                AppInfo.Version,
                _config.Enabled ? "Active" : "Paused");
        }

        // Runs each time the menu opens, so the numbers are current without any background work.
        private void RefreshStatusItems()
        {
            _statusItem.Text = string.Format("{0} v{1} ({2} switches)",
                AppInfo.Name, AppInfo.Version, _engine.SwitchCount);

            if (!_config.Enabled) _healthItem.Text = "Shortcuts: paused";
            else if (!_engine.IsHookInstalled) _healthItem.Text = "Shortcuts: NOT working (use Repair hook now)";
            else _healthItem.Text = string.Format("Shortcuts: working (hook refreshed {0}x)", _engine.RepairCount);
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            // Release any held synthetic modifier on lock screen, user switch, or RDP disconnect,
            // and start with a fresh hook when the user comes back.
            if (e.Reason == SessionSwitchReason.SessionUnlock) _engine.RequestRepair();
            else _engine.RequestReset();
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
            Application.ApplicationExit -= OnApplicationExit;
            _quitWait.Unregister(null);

            _engine.Dispose();

            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _menu.Dispose();
            _iconEnabled.Dispose();
            _iconPaused.Dispose();
            _uiThreadHandle.Dispose();
        }

        // Draws a tiny arrow icon (blue when active, gray when paused) at the exact size the
        // taskbar uses, so it stays sharp on scaled displays (125%, 150%, ...).
        private static Icon BuildBadgeIcon(Color backgroundColor, bool isActive)
        {
            int size = SystemInformation.SmallIconSize.Width;
            using (Bitmap bitmap = new Bitmap(size, size))
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Transparent);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.ScaleTransform(size / 16f, size / 16f); // Coordinates below assume 16x16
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
