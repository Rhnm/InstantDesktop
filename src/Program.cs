using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Forms;

namespace InstantDesktop
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            bool debugFlag = false;
            bool selfCheck = false;

            if (args != null)
            {
                foreach (string arg in args)
                {
                    if (string.Equals(arg, "--debug", StringComparison.OrdinalIgnoreCase))
                    {
                        debugFlag = true;
                    }
                    else if (string.Equals(arg, "--self-check", StringComparison.OrdinalIgnoreCase))
                    {
                        selfCheck = true;
                    }
                }
            }

            if (selfCheck)
            {
                int size = NativeMethods.InputSize;
                int expected = (IntPtr.Size == 8) ? 40 : 28;
                Console.WriteLine("InstantDesktop self-check: arch=" + (IntPtr.Size * 8) + "-bit INPUT_SIZE=" + size + " expected=" + expected);
                return (size == expected) ? 0 : 1;
            }

            bool createdNew;
            using (Mutex mutex = new Mutex(true, "Local\\InstantDesktop_SingleInstance", out createdNew))
            {
                if (!createdNew) return 0;

                AppConfig config = AppConfig.Load();
                if (debugFlag) config.DebugLogging = true;

                using (AsyncLogger logger = new AsyncLogger(config.DebugLogging))
                {
                    logger.Info("Starting InstantDesktop v2.0 PID=" + Process.GetCurrentProcess().Id + " INPUT_SIZE=" + NativeMethods.InputSize);

                    AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                    {
                        KeyboardHookEngine.SetClientAreaAnimation(true, config.ExplorerOnlyNotify);
                        logger.Info("UnhandledException: " + e.ExceptionObject);
                    };

                    AppDomain.CurrentDomain.ProcessExit += (s, e) =>
                    {
                        KeyboardHookEngine.SetClientAreaAnimation(true, config.ExplorerOnlyNotify);
                    };

                    using (KeyboardHookEngine engine = new KeyboardHookEngine(config, logger))
                    {
                        if (!engine.Start())
                        {
                            MessageBox.Show(
                                "Failed to install keyboard hook (Win32 error " + engine.LastHookError + ").",
                                "InstantDesktop",
                                MessageBoxButtons.OK,
                                MessageBoxIcon.Error);
                            return 1;
                        }

                        Application.EnableVisualStyles();
                        Application.SetCompatibleTextRenderingDefault(false);
                        Application.Run(new TrayAppContext(config, logger, engine));
                    }
                }
            }
            return 0;
        }
    }
}
