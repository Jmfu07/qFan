using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace ThinkFanControl
{
    /// <summary>
    /// Manages elevated auto-start at Windows logon via Task Scheduler (no UAC prompt,
    /// works on both AC and battery power, launches minimized to System Tray).
    /// </summary>
    public static class StartupManager
    {
        public const string TaskName = "qFan_AutoStart";

        public static bool IsAutoStartEnabled()
        {
            try
            {
                string stdout, stderr;
                int code = RunSchtasks("/Query /TN \"" + TaskName + "\"", out stdout, out stderr);
                return code == 0;
            }
            catch
            {
                return false;
            }
        }

        public static bool SetAutoStart(bool enable, out string error)
        {
            error = null;
            if (!enable)
            {
                string stdout, stderr;
                int code = RunSchtasks("/Delete /TN \"" + TaskName + "\" /F", out stdout, out stderr);
                if (code != 0 && IsAutoStartEnabled())
                {
                    error = string.IsNullOrEmpty(stderr) ? "No se pudo eliminar la tarea de inicio." : stderr.Trim();
                    return false;
                }
                return true;
            }

            string exePath = Process.GetCurrentProcess().MainModule.FileName;
            string workDir = Path.GetDirectoryName(exePath) ?? "";
            string userId = WindowsIdentity.GetCurrent().Name;

            string xml = BuildTaskXml(userId, exePath, workDir);
            string tempXml = Path.Combine(Path.GetTempPath(), "qFan_AutoStart_" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                File.WriteAllText(tempXml, xml, Encoding.Unicode);
                string stdout, stderr;
                int code = RunSchtasks("/Create /TN \"" + TaskName + "\" /XML \"" + tempXml + "\" /F", out stdout, out stderr);
                if (code != 0)
                {
                    error = string.IsNullOrEmpty(stderr) ? ("Error schtasks (codigo " + code + ").") : stderr.Trim();
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                try { if (File.Exists(tempXml)) File.Delete(tempXml); } catch { }
            }
        }

        private static string BuildTaskXml(string userId, string exePath, string workDir)
        {
            string escUser = SecurityElement.Escape(userId);
            string escExe = SecurityElement.Escape(exePath);
            string escDir = SecurityElement.Escape(workDir);

            return
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <RegistrationInfo>\r\n" +
                "    <Description>Inicia qFan minimizado en la bandeja del sistema con privilegios de administrador para control seguro de ventilador (PawnIO).</Description>\r\n" +
                "  </RegistrationInfo>\r\n" +
                "  <Triggers>\r\n" +
                "    <LogonTrigger>\r\n" +
                "      <Enabled>true</Enabled>\r\n" +
                "      <UserId>" + escUser + "</UserId>\r\n" +
                "      <Delay>PT5S</Delay>\r\n" +
                "    </LogonTrigger>\r\n" +
                "  </Triggers>\r\n" +
                "  <Principals>\r\n" +
                "    <Principal id=\"Author\">\r\n" +
                "      <UserId>" + escUser + "</UserId>\r\n" +
                "      <LogonType>InteractiveToken</LogonType>\r\n" +
                "      <RunLevel>HighestAvailable</RunLevel>\r\n" +
                "    </Principal>\r\n" +
                "  </Principals>\r\n" +
                "  <Settings>\r\n" +
                "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                "    <AllowHardTerminate>false</AllowHardTerminate>\r\n" +
                "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
                "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
                "    <IdleSettings>\r\n" +
                "      <StopOnIdleEnd>false</StopOnIdleEnd>\r\n" +
                "      <RestartOnIdle>false</RestartOnIdle>\r\n" +
                "    </IdleSettings>\r\n" +
                "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
                "    <Enabled>true</Enabled>\r\n" +
                "    <Hidden>false</Hidden>\r\n" +
                "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
                "    <WakeToRun>false</WakeToRun>\r\n" +
                "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                "    <Priority>7</Priority>\r\n" +
                "  </Settings>\r\n" +
                "  <Actions Context=\"Author\">\r\n" +
                "    <Exec>\r\n" +
                "      <Command>" + escExe + "</Command>\r\n" +
                "      <Arguments>--minimized</Arguments>\r\n" +
                "      <WorkingDirectory>" + escDir + "</WorkingDirectory>\r\n" +
                "    </Exec>\r\n" +
                "  </Actions>\r\n" +
                "</Task>\r\n";
        }

        private static int RunSchtasks(string args, out string stdout, out string stderr)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = "schtasks.exe";
            psi.Arguments = args;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;

            using (Process p = Process.Start(psi))
            {
                stdout = p.StandardOutput.ReadToEnd();
                stderr = p.StandardError.ReadToEnd();
                p.WaitForExit(8000);
                return p.ExitCode;
            }
        }
    }
}
