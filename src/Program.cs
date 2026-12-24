using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Forms;

namespace InstantDesktop
{
    /// <summary>
    /// Application entry point.
    /// Parses CLI flags (--debug, --self-check, --quit), ensures only one copy runs at a time,
    /// registers crash-safe animation recovery, and starts the hook + tray icon.
    /// </summary>
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            bool debugFlag = HasFlag(args, "--debug");
            bool selfCheck = HasFlag(args, "--self-check");

            if (selfCheck)
            {
                return RunSelfCheck();
            }

            // Prevent accidentally launching two copies that would fight over keyboard hooks.
            bool isFirstInstance;
            using (EventWaitHandle quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, AppInfo.QuitEventName))
            using (Mutex singleInstance = new Mutex(true, AppInfo.MutexName, out isFirstInstance))
            {
                if (HasFlag(args, "--quit"))
                {
                    return isFirstInstance ? 0 : AskRunningCopyToQuit(quitSignal, singleInstance);
                }
                if (!isFirstInstance) return 0;

                AppConfig config = AppConfig.Load();
                if (debugFlag) config.DebugLogging = true;

                using (AsyncLogger logger = new AsyncLogger(config.DebugLogging))
                {
                    logger.Info(string.Format("Starting {0} v{1} PID={2} INPUT_SIZE={3}",
                        AppInfo.Name, AppInfo.Version, Process.GetCurrentProcess().Id, NativeMethods.InputSize));

                    RegisterSafetyHandlers(config, logger);
                    ProcessTuning.Apply(logger);

                    using (KeyboardHookEngine engine = new KeyboardHookEngine(config, logger))
                    {
                        if (!engine.Start())
                        {
                            MessageBox.Show(
                                "Failed to install keyboard hook (Win32 error " + engine.LastHookError + ").",
                                AppInfo.Name,
                                MessageBoxButtons.OK,
                                MessageBoxIcon.Error);
                            return 1;
                        }

                        Application.EnableVisualStyles();
                        Application.SetCompatibleTextRenderingDefault(false);
                        Application.Run(new TrayAppContext(config, logger, engine, quitSignal));
                    }
                }
            }

            return 0;
        }

        private static bool HasFlag(string[] args, string flagName)
        {
            if (args == null) return false;
            foreach (string arg in args)
            {
                if (string.Equals(arg, flagName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        // Lets build.ps1 (or you) close the running copy cleanly, so no key is left held down.
        // Returns 0 once the other copy has really gone.
        private static int AskRunningCopyToQuit(EventWaitHandle quitSignal, Mutex singleInstance)
        {
            quitSignal.Set();
            try
            {
                if (!singleInstance.WaitOne(5000)) return 1;
                singleInstance.ReleaseMutex();
            }
            catch (AbandonedMutexException) { } // It closed without releasing the mutex: also gone.
            return 0;
        }

        // Quick CI/developer check that verifies SendInput's struct size matches Windows' ABI.
        private static int RunSelfCheck()
        {
            int actualSize = NativeMethods.InputSize;
            int expectedSize = (IntPtr.Size == 8) ? 40 : 28;
            Console.WriteLine(string.Format("{0} v{1} self-check: arch={2}-bit INPUT_SIZE={3} expected={4}",
                AppInfo.Name, AppInfo.Version, IntPtr.Size * 8, actualSize, expectedSize));
            return (actualSize == expectedSize) ? 0 : 1;
        }

        // Guarantees Windows' app animation flag is restored even on crashes or forced exits.
        private static void RegisterSafetyHandlers(AppConfig config, AsyncLogger logger)
        {
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                KeyboardHookEngine.SetClientAreaAnimation(true, config.ExplorerOnlyNotify);
                logger.Info("UnhandledException: " + e.ExceptionObject);
            };

            AppDomain.CurrentDomain.ProcessExit += delegate
            {
                KeyboardHookEngine.SetClientAreaAnimation(true, config.ExplorerOnlyNotify);
            };
        }
    }
}
