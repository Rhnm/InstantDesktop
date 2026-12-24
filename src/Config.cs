using System;
using System.IO;
using System.Text;

namespace InstantDesktop
{
    /// <summary>
    /// Stores user preferences in a plain-text file: %AppData%\InstantDesktop\config.ini.
    /// No JSON library is required, and humans can read or edit the file directly in Notepad.
    /// </summary>
    internal sealed class AppConfig
    {
        // Master on/off switch for all features.
        public bool Enabled { get; set; }

        // Remove the desktop slide delay when pressing Ctrl + Win + Left / Right.
        public bool EnableCtrlWinArrows { get; set; }

        // Let Win + < and Win + > cycle between Virtual Desktops instantly.
        public bool EnableWinCommaPeriod { get; set; }

        // If true, Win + , and Win + . also work without holding Shift.
        // Set false to keep Win + . for the Windows Emoji Picker.
        public bool AllowUnshiftedCommaPeriod { get; set; }

        // Map Win + Tab (and Win + Shift + Tab) to native Alt + Tab while leaving Alt + Tab intact.
        public bool EnableWinTabAsAltTab { get; set; }

        // Win + Alt + 1..9 goes straight to that desktop; Win + Alt + ` goes back to the last one.
        public bool EnableDesktopJump { get; set; }

        // Fallback for Windows builds where Explorer caches the animation flag.
        // When true, notifies only Shell_TrayWnd (Explorer), never browsers or other apps.
        public bool ExplorerOnlyNotify { get; set; }

        // How long to keep the animation flag paused after the last desktop switch (in ms).
        // Rapid taps extend this timer so multi-desktop jumps stay instant.
        public int RestoreDelayMs { get; set; }

        // Opt-in async logging to %LocalAppData%\InstantDesktop\debug.log (off by default).
        public bool DebugLogging { get; set; }

        public AppConfig()
        {
            // Sensible defaults for first run.
            Enabled = true;
            EnableCtrlWinArrows = true;
            EnableWinCommaPeriod = true;
            AllowUnshiftedCommaPeriod = true;
            EnableWinTabAsAltTab = true;
            EnableDesktopJump = true;
            ExplorerOnlyNotify = false;
            RestoreDelayMs = 280;
            DebugLogging = false;
        }

        public static string ConfigDirectory
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    AppInfo.Name);
            }
        }

        public static string ConfigPath
        {
            get { return Path.Combine(ConfigDirectory, "config.ini"); }
        }

        /// <summary>
        /// Loads settings from config.ini, creating a default file if it does not exist yet.
        /// Any invalid or missing lines fall back cleanly to default values.
        /// </summary>
        public static AppConfig Load()
        {
            AppConfig cfg = new AppConfig();
            try
            {
                if (!File.Exists(ConfigPath))
                {
                    cfg.Save();
                    return cfg;
                }

                string[] lines = File.ReadAllLines(ConfigPath, Encoding.UTF8);
                foreach (string rawLine in lines)
                {
                    string line = rawLine.Trim();

                    // Skip blank lines and comments starting with '#' or ';'.
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";"))
                    {
                        continue;
                    }

                    int equalsIndex = line.IndexOf('=');
                    if (equalsIndex <= 0) continue;

                    string key = line.Substring(0, equalsIndex).Trim().ToLowerInvariant();
                    string value = line.Substring(equalsIndex + 1).Trim();
                    ApplySetting(cfg, key, value);
                }
            }
            catch
            {
                // Keep defaults if the file is unreadable or locked.
            }
            return cfg;
        }

        /// <summary>
        /// Writes all current settings to config.ini using UTF-8 without BOM.
        /// </summary>
        public void Save()
        {
            try
            {
                Directory.CreateDirectory(ConfigDirectory);

                StringBuilder sb = new StringBuilder();
                sb.AppendLine("# InstantDesktop configuration");
                sb.AppendLine("# Tray menu toggles apply immediately; restart after manual edits.");
                sb.AppendLine();
                sb.AppendLine("Enabled=" + FormatBool(Enabled));
                sb.AppendLine("EnableCtrlWinArrows=" + FormatBool(EnableCtrlWinArrows));
                sb.AppendLine("EnableWinCommaPeriod=" + FormatBool(EnableWinCommaPeriod));
                sb.AppendLine("# Set false to keep Win+. for Emoji Picker and use only Win+Shift+, / Win+Shift+.");
                sb.AppendLine("AllowUnshiftedCommaPeriod=" + FormatBool(AllowUnshiftedCommaPeriod));
                sb.AppendLine("EnableWinTabAsAltTab=" + FormatBool(EnableWinTabAsAltTab));
                sb.AppendLine("# Win+Alt+1..9 jumps to that desktop, Win+Alt+` goes back to the last one");
                sb.AppendLine("EnableDesktopJump=" + FormatBool(EnableDesktopJump));
                sb.AppendLine("# Fallback for builds where Explorer caches ClientAreaAnimation (never broadcasts to apps)");
                sb.AppendLine("ExplorerOnlyNotify=" + FormatBool(ExplorerOnlyNotify));
                sb.AppendLine("RestoreDelayMs=" + RestoreDelayMs);
                sb.AppendLine("DebugLogging=" + FormatBool(DebugLogging));

                File.WriteAllText(ConfigPath, sb.ToString(), new UTF8Encoding(false));
            }
            catch
            {
                // Ignore write failures in read-only or restricted environments.
            }
        }

        private static void ApplySetting(AppConfig cfg, string key, string value)
        {
            switch (key)
            {
                case "enabled":
                    cfg.Enabled = ParseBoolOrKeep(value, cfg.Enabled);
                    break;
                case "enablectrlwinarrows":
                    cfg.EnableCtrlWinArrows = ParseBoolOrKeep(value, cfg.EnableCtrlWinArrows);
                    break;
                case "enablewincommaperiod":
                    cfg.EnableWinCommaPeriod = ParseBoolOrKeep(value, cfg.EnableWinCommaPeriod);
                    break;
                case "allowunshiftedcommaperiod":
                    cfg.AllowUnshiftedCommaPeriod = ParseBoolOrKeep(value, cfg.AllowUnshiftedCommaPeriod);
                    break;
                case "enablewintabasalttab":
                    cfg.EnableWinTabAsAltTab = ParseBoolOrKeep(value, cfg.EnableWinTabAsAltTab);
                    break;
                case "enabledesktopjump":
                    cfg.EnableDesktopJump = ParseBoolOrKeep(value, cfg.EnableDesktopJump);
                    break;
                case "exploreronlynotify":
                    cfg.ExplorerOnlyNotify = ParseBoolOrKeep(value, cfg.ExplorerOnlyNotify);
                    break;
                case "restoredelayms":
                    int parsed;
                    if (int.TryParse(value, out parsed))
                    {
                        cfg.RestoreDelayMs = Clamp(parsed, 50, 2000);
                    }
                    break;
                case "debuglogging":
                    cfg.DebugLogging = ParseBoolOrKeep(value, cfg.DebugLogging);
                    break;
            }
        }

        private static bool ParseBoolOrKeep(string value, bool current)
        {
            bool parsed;
            return bool.TryParse(value, out parsed) ? parsed : current;
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static string FormatBool(bool value)
        {
            return value ? "true" : "false";
        }
    }
}
