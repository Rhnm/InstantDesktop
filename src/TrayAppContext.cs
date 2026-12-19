using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;

namespace InstantDesktop
{
    internal sealed class TrayAppContext : ApplicationContext
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppName = "InstantDesktop";

        private readonly AppConfig _config;
        private readonly AsyncLogger _logger;
        private readonly KeyboardHookEngine _engine;
        private readonly Control _uiMarshal;

        private readonly NotifyIcon _trayIcon;
        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _enabledItem;
        private readonly ToolStripMenuItem _winTabItem;
        private readonly ToolStripMenuItem _commaPeriodItem;
        private readonly ToolStripMenuItem _unshiftedItem;
        private readonly ToolStripMenuItem _explorerNotifyItem;
        private readonly ToolStripMenuItem _debugLogItem;
        private readonly ToolStripMenuItem _startupItem;

        private readonly Icon _iconEnabled;
        private readonly Icon _iconPaused;
        private bool _cleanedUp = false;

        public TrayAppContext(AppConfig config, AsyncLogger logger, KeyboardHookEngine engine)
        {
            _config = config;
            _logger = logger;
            _engine = engine;

            _uiMarshal = new Control();
            IntPtr unused = _uiMarshal.Handle;

            _iconEnabled = BuildBadgeIcon(Color.FromArgb(0, 120, 212), true);
            _iconPaused = BuildBadgeIcon(Color.FromArgb(120, 120, 120), false);

            _statusItem = new ToolStripMenuItem("InstantDesktop v2.0 (0 switches)") { Enabled = false };
            _enabledItem = new ToolStripMenuItem("Enabled", null, OnToggleEnabled) { Checked = _config.Enabled };
            _winTabItem = new ToolStripMenuItem("Win+Tab as Alt+Tab (hold & cycle)", null, OnToggleWinTab) { Checked = _config.EnableWinTabAsAltTab };
            _commaPeriodItem = new ToolStripMenuItem("Win+</> cycles desktops", null, OnToggleCommaPeriod) { Checked = _config.EnableWinCommaPeriod };
            _unshiftedItem = new ToolStripMenuItem("Also allow unshifted Win+, / Win+.", null, OnToggleUnshifted) { Checked = _config.AllowUnshiftedCommaPeriod, Enabled = _config.EnableWinCommaPeriod };
            _explorerNotifyItem = new ToolStripMenuItem("Explorer-only notify fallback", null, OnToggleExplorerNotify) { Checked = _config.ExplorerOnlyNotify };
            _debugLogItem = new ToolStripMenuItem("Debug logging (async)", null, OnToggleDebugLog) { Checked = _config.DebugLogging };
            _startupItem = new ToolStripMenuItem("Start with Windows", null, OnToggleStartup) { Checked = IsStartupEnabled() };

            ToolStripMenuItem openConfigItem = new ToolStripMenuItem("Open config.ini", null, OnOpenConfig);
            ToolStripMenuItem openLogItem = new ToolStripMenuItem("Open debug log folder", null, OnOpenLogFolder);
            ToolStripMenuItem exitItem = new ToolStripMenuItem("Exit", null, OnExit);

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add(_statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_enabledItem);
            menu.Items.Add(_winTabItem);
            menu.Items.Add(_commaPeriodItem);
            menu.Items.Add(_unshiftedItem);
            menu.Items.Add(_explorerNotifyItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_startupItem);
            menu.Items.Add(_debugLogItem);
            menu.Items.Add(openConfigItem);
            menu.Items.Add(openLogItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exitItem);

            _trayIcon = new NotifyIcon
            {
                Icon = _config.Enabled ? _iconEnabled : _iconPaused,
                Text = _config.Enabled ? "InstantDesktop v2.0 - Active" : "InstantDesktop v2.0 - Paused",
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.DoubleClick += OnToggleEnabled;

            _engine.SwitchCountChanged += OnSwitchCountChanged;

            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.SessionEnding += OnSessionEnding;
            Application.ApplicationExit += OnApplicationExit;
        }

        private void OnSwitchCountChanged(int count)
        {
            if (_cleanedUp || !_uiMarshal.IsHandleCreated) return;
            try
            {
                _uiMarshal.BeginInvoke((Action)(() =>
                {
                    if (!_cleanedUp)
                    {
                        _statusItem.Text = string.Format("InstantDesktop v2.0 ({0} switches)", count);
                    }
                }));
            }
            catch { }
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            // Release any held synthetic modifier if user locks screen / switches user / RDP disconnects
            _engine.ResetTransientState();
        }

        private void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            Cleanup();
        }

        private void OnApplicationExit(object sender, EventArgs e)
        {
            Cleanup();
        }

        private void OnToggleEnabled(object sender, EventArgs e)
        {
            _config.Enabled = !_config.Enabled;
            _config.Save();
            _enabledItem.Checked = _config.Enabled;
            _trayIcon.Icon = _config.Enabled ? _iconEnabled : _iconPaused;
            _trayIcon.Text = _config.Enabled ? "InstantDesktop v2.0 - Active" : "InstantDesktop v2.0 - Paused";
            if (!_config.Enabled) _engine.ResetTransientState();
        }

        private void OnToggleWinTab(object sender, EventArgs e)
        {
            _config.EnableWinTabAsAltTab = !_config.EnableWinTabAsAltTab;
            _config.Save();
            _winTabItem.Checked = _config.EnableWinTabAsAltTab;
            if (!_config.EnableWinTabAsAltTab) _engine.ResetTransientState();
        }

        private void OnToggleCommaPeriod(object sender, EventArgs e)
        {
            _config.EnableWinCommaPeriod = !_config.EnableWinCommaPeriod;
            _config.Save();
            _commaPeriodItem.Checked = _config.EnableWinCommaPeriod;
            _unshiftedItem.Enabled = _config.EnableWinCommaPeriod;
        }

        private void OnToggleUnshifted(object sender, EventArgs e)
        {
            _config.AllowUnshiftedCommaPeriod = !_config.AllowUnshiftedCommaPeriod;
            _config.Save();
            _unshiftedItem.Checked = _config.AllowUnshiftedCommaPeriod;
        }

        private void OnToggleExplorerNotify(object sender, EventArgs e)
        {
            _config.ExplorerOnlyNotify = !_config.ExplorerOnlyNotify;
            _config.Save();
            _explorerNotifyItem.Checked = _config.ExplorerOnlyNotify;
        }

        private void OnToggleDebugLog(object sender, EventArgs e)
        {
            _config.DebugLogging = !_config.DebugLogging;
            _config.Save();
            _logger.Enabled = _config.DebugLogging;
            _debugLogItem.Checked = _config.DebugLogging;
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
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
            {
                return key != null && key.GetValue(AppName) != null;
            }
        }

        private void OnToggleStartup(object sender, EventArgs e)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
            {
                if (key == null) return;
                if (IsStartupEnabled())
                {
                    key.DeleteValue(AppName, false);
                    _startupItem.Checked = false;
                }
                else
                {
                    key.SetValue(AppName, "\"" + Application.ExecutablePath + "\"");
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
            _engine.SwitchCountChanged -= OnSwitchCountChanged;

            _engine.Dispose();

            if (_trayIcon != null) _trayIcon.Visible = false;
            if (_iconEnabled != null) _iconEnabled.Dispose();
            if (_iconPaused != null) _iconPaused.Dispose();
            if (_uiMarshal != null) _uiMarshal.Dispose();
        }

        private static Icon BuildBadgeIcon(Color bg, bool active)
        {
            using (Bitmap bmp = new Bitmap(16, 16))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                using (SolidBrush brush = new SolidBrush(bg))
                {
                    g.FillRectangle(brush, 1, 1, 14, 14);
                }
                using (Pen pen = new Pen(Color.White, 1.5f))
                {
                    if (active)
                    {
                        g.DrawLine(pen, 4, 8, 12, 8);
                        g.DrawLine(pen, 9, 5, 12, 8);
                        g.DrawLine(pen, 9, 11, 12, 8);
                    }
                    else
                    {
                        g.DrawLine(pen, 5, 5, 5, 11);
                        g.DrawLine(pen, 10, 5, 10, 11);
                    }
                }
                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    return (Icon)Icon.FromHandle(hIcon).Clone();
                }
                finally
                {
                    NativeMethods.DestroyIcon(hIcon);
                }
            }
        }
    }
}
