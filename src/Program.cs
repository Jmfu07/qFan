using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ThinkFanControl
{
    internal static class Program
    {
        private delegate bool ConsoleCtrlDelegate(int ctrlType);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate handlerRoutine, bool add);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessShutdownParameters(uint dwLevel, uint dwFlags);

        // Keep static rooted delegate reference so GC never collects unmanaged callback
        private static readonly ConsoleCtrlDelegate ConsoleCtrlHandlerRef = OnConsoleCtrlEvent;

        private static ThinkPadEC _globalEc;
        internal static volatile bool LitssvcStoppedByQFan = false;

        [STAThread]
        private static void Main(string[] args)
        {
            bool startMinimized = false;
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--minimized", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(args[i], "/minimized", StringComparison.OrdinalIgnoreCase))
                    {
                        startMinimized = true;
                    }
                }
            }
            bool createdNew;
            using (Mutex singleInstance = new Mutex(true, "Local\\ThinkFanControl_PawnIO_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show(
                        "qFan ya se esta ejecutando (revisa la bandeja del sistema).",
                        "qFan",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return;
                }

                // Request highest application shutdown priority (0x3FF) so Windows notifies qFan
                // before services/drivers begin tearing down during OS shutdown/restart.
                try { SetProcessShutdownParameters(0x3FF, 0); } catch { }

                // Register Win32 console control handler (CTRL_C, CTRL_CLOSE, CTRL_LOGOFF, CTRL_SHUTDOWN)
                try { SetConsoleCtrlHandler(ConsoleCtrlHandlerRef, true); } catch { }

                // Register .NET process exit (atexit), Console SIGINT, unhandled exception & session ending hooks
                try
                {
                    Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e)
                    {
                        EmergencyShutdownRestore(true);
                    };
                }
                catch { }

                AppDomain.CurrentDomain.ProcessExit += delegate
                {
                    EmergencyShutdownRestore(true);
                };

                AppDomain.CurrentDomain.UnhandledException += delegate
                {
                    EmergencyShutdownRestore(true);
                };

                TaskScheduler.UnobservedTaskException += delegate(object s, UnobservedTaskExceptionEventArgs e)
                {
                    EmergencyShutdownRestore(false);
                    e.SetObserved();
                };

                SystemEvents.SessionEnding += OnSessionEnding;
                SystemEvents.SessionEnded += OnSessionEnded;

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                {
                    EmergencyShutdownRestore(false);
                    MessageBox.Show(
                        "Error inesperado (ventilador restaurado por seguridad a BIOS Auto 0x80):\n" + e.Exception.Message,
                        "qFan - Fail-Safe",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                };

                // Always auto-start PawnIO kernel driver whenever qFan.exe is launched
                PawnIODriver.TryStartDriverService();

                _globalEc = new ThinkPadEC();
                try
                {
                    AppConfig config = AppConfig.Load();
                    if (config.DefaultMode == FanControlMode.Anticheat)
                    {
                        config.DefaultMode = FanControlMode.Smart;
                    }
                    Application.Run(new MainForm(_globalEc, config, startMinimized));
                }
                finally
                {
                    SystemEvents.SessionEnding -= OnSessionEnding;
                    SystemEvents.SessionEnded -= OnSessionEnded;
                    try { SetConsoleCtrlHandler(ConsoleCtrlHandlerRef, false); } catch { }
                    EmergencyShutdownRestore(true);
                    _globalEc.Dispose();
                }
            }
        }

        private static bool OnConsoleCtrlEvent(int ctrlType)
        {
            // 0=CTRL_C, 1=CTRL_BREAK, 2=CTRL_CLOSE, 5=CTRL_LOGOFF, 6=CTRL_SHUTDOWN
            EmergencyShutdownRestore(true);
            return false;
        }

        private static void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            EmergencyShutdownRestore(false);
        }

        private static void OnSessionEnded(object sender, SessionEndedEventArgs e)
        {
            EmergencyShutdownRestore(true);
        }

        /// <summary>
        /// Thread-safe emergency fail-safe: writes 0x80 (BIOS Auto) directly to 0x2F (<100ms),
        /// optionally releases PawnIO handle, and restarts Lenovo LITSSVC if qFan had paused it.
        /// </summary>
        internal static void EmergencyShutdownRestore(bool unloadDriver)
        {
            try
            {
                ThinkPadEC ec = _globalEc;
                if (ec != null && ec.IsConnected)
                {
                    ec.EmergencyRestoreBiosFast(unloadDriver);
                }
            }
            catch { }

            try
            {
                if (LitssvcStoppedByQFan)
                {
                    PawnIODriver.TryStartNamedService("LITSSVC");
                    LitssvcStoppedByQFan = false;
                }
            }
            catch { }
        }
    }
}
