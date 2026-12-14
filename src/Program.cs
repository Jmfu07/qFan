using System;
using System.Threading;
using System.Windows.Forms;

namespace ThinkFanControl
{
    internal static class Program
    {
        private static ThinkPadEC _globalEc;

        [STAThread]
        private static void Main()
        {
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

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                AppDomain.CurrentDomain.UnhandledException += delegate
                {
                    RestoreBiosSafely();
                };

                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                {
                    RestoreBiosSafely();
                    MessageBox.Show("Error inesperado (ventilador restaurado a BIOS Auto):\n" + e.Exception.Message,
                        "qFan", MessageBoxButtons.OK, MessageBoxIcon.Error);
                };

                // Always auto-start PawnIO kernel driver whenever qFan.exe is launched!
                PawnIODriver.TryStartDriverService();

                _globalEc = new ThinkPadEC();
                try
                {
                    AppConfig config = AppConfig.Load();
                    // Never boot stuck in Anticheat mode: always connect to PawnIO on fresh app launch
                    if (config.DefaultMode == FanControlMode.Anticheat)
                    {
                        config.DefaultMode = FanControlMode.Smart;
                    }
                    Application.Run(new MainForm(_globalEc, config));
                }
                finally
                {
                    RestoreBiosSafely();
                    _globalEc.Dispose();
                }
            }
        }

        private static void RestoreBiosSafely()
        {
            try
            {
                if (_globalEc != null && _globalEc.IsConnected)
                {
                    _globalEc.SetBiosAuto();
                    _globalEc.Disconnect(false, false);
                }
            }
            catch { }
        }
    }
}
