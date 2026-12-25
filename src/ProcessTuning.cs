using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace InstantDesktop
{
    /// <summary>
    /// Keeps the app quick to answer after hours of sitting idle in the background.
    ///
    /// Why this matters: Windows gives a keyboard hook only a fraction of a second to respond.
    /// On a PC that is short of memory, Windows moves idle apps out to disk. Loading this app
    /// back in could then miss that deadline, and Windows would silently switch the hook off.
    ///
    /// Everything here uses documented kernel32 calls on our own process only. Nothing is saved
    /// to the registry and no administrator rights are needed.
    /// </summary>
    internal static class ProcessTuning
    {
        // The app needs roughly this much memory to run; reserve it so it is never paged out.
        private const int ReservedMemoryBytes = 32 * 1024 * 1024;
        private const int SoftMaximumMemoryBytes = 64 * 1024 * 1024;

        private const uint QUOTA_LIMITS_HARDWS_MIN_ENABLE = 0x1;  // Treat the minimum as a guarantee
        private const uint QUOTA_LIMITS_HARDWS_MAX_DISABLE = 0x8; // Allow going above the maximum

        private const int ProcessPowerThrottling = 4;
        private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
        private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_POWER_THROTTLING_STATE
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessWorkingSetSizeEx(IntPtr process, IntPtr minimum, IntPtr maximum, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessInformation(
            IntPtr process, int infoClass, ref PROCESS_POWER_THROTTLING_STATE info, uint infoSize);

        /// <summary>
        /// Applies all tuning. Each step is optional: if one is refused, the app still works.
        /// </summary>
        public static void Apply(AsyncLogger logger)
        {
            CompileHotCodeNow(logger);
            logger.Info("Tuning: reserveMemory=" + TryReserveMemory()
                + " highPriority=" + TryRaisePriority()
                + " noPowerThrottling=" + TryDisablePowerThrottling());
        }

        private static bool TryReserveMemory()
        {
            return SetProcessWorkingSetSizeEx(
                GetCurrentProcess(),
                new IntPtr(ReservedMemoryBytes),
                new IntPtr(SoftMaximumMemoryBytes),
                QUOTA_LIMITS_HARDWS_MIN_ENABLE | QUOTA_LIMITS_HARDWS_MAX_DISABLE);
        }

        // High priority is safe here because the app does almost nothing: it only wakes for a
        // few microseconds per keystroke. (PowerToys Keyboard Manager runs at High as well.)
        private static bool TryRaisePriority()
        {
            try
            {
                using (Process self = Process.GetCurrentProcess())
                {
                    self.PriorityClass = ProcessPriorityClass.High;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        // Windows 11 can run background apps slowly to save power ("Efficiency mode"). Opt out.
        private static bool TryDisablePowerThrottling()
        {
            try
            {
                PROCESS_POWER_THROTTLING_STATE state = new PROCESS_POWER_THROTTLING_STATE();
                state.Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION;
                state.ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED;
                state.StateMask = 0; // 0 = never throttle
                return SetProcessInformation(
                    GetCurrentProcess(), ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf(state));
            }
            catch (EntryPointNotFoundException)
            {
                return false; // Older Windows version without this call
            }
        }

        // .NET normally compiles each method the first time it runs. Do it up front instead,
        // so the very first shortcut after sign-in is as fast as every later one.
        private static void CompileHotCodeNow(AsyncLogger logger)
        {
            try
            {
                Marshal.PrelinkAll(typeof(NativeMethods));

                Type[] hotTypes = { typeof(KeyboardHookEngine), typeof(ShortcutLogic), typeof(NativeMethods), typeof(AppConfig),
                    typeof(DesktopNavigator), typeof(DesktopHistory) };
                foreach (Type type in hotTypes)
                {
                    MethodInfo[] methods = type.GetMethods(
                        BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static |
                        BindingFlags.Public | BindingFlags.NonPublic);
                    foreach (MethodInfo method in methods)
                    {
                        if (method.GetMethodBody() != null) RuntimeHelpers.PrepareMethod(method.MethodHandle);
                    }
                }
            }
            catch (Exception ex)
            {
                // Only costs a few milliseconds later on, so never stop the app for it.
                logger.Info("CompileHotCodeNow skipped: " + ex.Message);
            }
        }
    }
}
