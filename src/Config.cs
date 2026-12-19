using System;
using System.IO;
using System.Text;

namespace InstantDesktop
{
    internal sealed class AppConfig
    {
        public bool Enabled { get; set; }
        public bool EnableCtrlWinArrows { get; set; }
        public bool EnableWinCommaPeriod { get; set; }
        public bool AllowUnshiftedCommaPeriod { get; set; }
        public bool EnableWinTabAsAltTab { get; set; }
        public bool ExplorerOnlyNotify { get; set; }
        public int RestoreDelayMs { get; set; }
        public bool DebugLogging { get; set; }

        public AppConfig()
        {
            Enabled = true;
            EnableCtrlWinArrows = true;
            EnableWinCommaPeriod = true;
            AllowUnshiftedCommaPeriod = true;
            EnableWinTabAsAltTab = true;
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
                    "InstantDesktop");
            }
        }

        public static string ConfigPath
        {
            get { return Path.Combine(ConfigDirectory, "config.ini"); }
        }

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
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";"))
                    {
                        continue;
                    }

                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;

                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();

                    bool b;
                    int n;
                    switch (key.ToLowerInvariant())
                    {
                        case "enabled":
                            if (bool.TryParse(val, out b)) cfg.Enabled = b;
                            break;
                        case "enablectrlwinarrows":
                            if (bool.TryParse(val, out b)) cfg.EnableCtrlWinArrows = b;
                            break;
                        case "enablewincommaperiod":
                            if (bool.TryParse(val, out b)) cfg.EnableWinCommaPeriod = b;
                            break;
                        case "allowunshiftedcommaperiod":
                            if (bool.TryParse(val, out b)) cfg.AllowUnshiftedCommaPeriod = b;
                            break;
                        case "enablewintabasalttab":
                            if (bool.TryParse(val, out b)) cfg.EnableWinTabAsAltTab = b;
                            break;
                        case "exploreronlynotify":
                            if (bool.TryParse(val, out b)) cfg.ExplorerOnlyNotify = b;
                            break;
                        case "restoredelayms":
                            if (int.TryParse(val, out n))
                            {
                                if (n < 50) n = 50;
                                if (n > 2000) n = 2000;
                                cfg.RestoreDelayMs = n;
                            }
                            break;
                        case "debuglogging":
                            if (bool.TryParse(val, out b)) cfg.DebugLogging = b;
                            break;
                    }
                }
            }
            catch
            {
                // Fall back to safe defaults if config cannot be read
            }
            return cfg;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(ConfigDirectory);
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("# InstantDesktop configuration");
                sb.AppendLine("# Changes take effect after restarting InstantDesktop (or toggling via the tray menu).");
                sb.AppendLine();
                sb.AppendLine("Enabled=" + Enabled.ToString().ToLowerInvariant());
                sb.AppendLine("EnableCtrlWinArrows=" + EnableCtrlWinArrows.ToString().ToLowerInvariant());
                sb.AppendLine("EnableWinCommaPeriod=" + EnableWinCommaPeriod.ToString().ToLowerInvariant());
                sb.AppendLine("# Set false to keep Win+. for Emoji Picker and use only Win+Shift+, / Win+Shift+.");
                sb.AppendLine("AllowUnshiftedCommaPeriod=" + AllowUnshiftedCommaPeriod.ToString().ToLowerInvariant());
                sb.AppendLine("EnableWinTabAsAltTab=" + EnableWinTabAsAltTab.ToString().ToLowerInvariant());
                sb.AppendLine("# Fallback for builds where Explorer caches ClientAreaAnimation (never broadcasts to apps)");
                sb.AppendLine("ExplorerOnlyNotify=" + ExplorerOnlyNotify.ToString().ToLowerInvariant());
                sb.AppendLine("RestoreDelayMs=" + RestoreDelayMs);
                sb.AppendLine("DebugLogging=" + DebugLogging.ToString().ToLowerInvariant());

                File.WriteAllText(ConfigPath, sb.ToString(), new UTF8Encoding(false));
            }
            catch
            {
                // Ignore write failures in locked-down environments
            }
        }
    }
}
