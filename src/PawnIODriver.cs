using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ThinkFanControl
{
    /// <summary>
    /// Direct kernel device client for PawnIO (\\.\GLOBALROOT\Device\PawnIO)
    /// plus Windows SCM service health/start/stop management.
    /// Avoids pinning PawnIOLib.dll and detects driver unload/reload immediately.
    /// </summary>
    public sealed class PawnIODriver : IDisposable
    {
        // PawnIO documented IOCTLs (device type 41394, METHOD_BUFFERED, FILE_ANY_ACCESS)
        private const uint PAWNIO_DEVICE_TYPE = 41394;
        private const uint IOCTL_PIO_LOAD_BINARY = (PAWNIO_DEVICE_TYPE << 16) | (0x821u << 2);
        private const uint IOCTL_PIO_EXECUTE_FN  = (PAWNIO_DEVICE_TYPE << 16) | (0x841u << 2);
        private const int FN_NAME_LEN = 32;

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;

        // SCM constants
        private const uint SC_MANAGER_CONNECT = 0x0001;
        private const uint SERVICE_QUERY_STATUS = 0x0004;
        private const uint SERVICE_START = 0x0010;
        private const uint SERVICE_STOP = 0x0020;
        private const int SERVICE_STOPPED = 1;
        private const int SERVICE_STOP_PENDING = 3;
        private const int SERVICE_RUNNING = 4;
        private const int SERVICE_CONTROL_STOP = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS
        {
            public int dwServiceType;
            public int dwCurrentState;
            public int dwControlsAccepted;
            public int dwWin32ExitCode;
            public int dwServiceSpecificExitCode;
            public int dwCheckPoint;
            public int dwWaitHint;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            byte[] lpInBuffer,
            int nInBufferSize,
            byte[] lpOutBuffer,
            int nOutBufferSize,
            out int lpBytesReturned,
            IntPtr lpOverlapped);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenSCManagerW(string machineName, string databaseName, uint dwAccess);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool StartServiceW(IntPtr hService, int dwNumServiceArgs, IntPtr lpServiceArgVectors);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool ControlService(IntPtr hService, int dwControl, out SERVICE_STATUS lpServiceStatus);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr hSCObject);

        private SafeFileHandle _deviceHandle;
        private int _consecutiveErrors = 0;

        public bool IsOpen
        {
            get { return _deviceHandle != null && !_deviceHandle.IsInvalid && !_deviceHandle.IsClosed; }
        }

        public string LastError { get; private set; }

        /// <summary>
        /// Queries Windows SCM for PawnIO kernel driver state:
        /// returns 4 = RUNNING, 1 = STOPPED, 3 = STOP_PENDING, 0 = NOT_INSTALLED / inaccessible.
        /// </summary>
        public static int GetPawnIoServiceState()
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return 0;
            try
            {
                IntPtr svc = OpenServiceW(scm, "PawnIO", SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero) return 0;
                try
                {
                    SERVICE_STATUS st;
                    if (QueryServiceStatus(svc, out st))
                    {
                        return st.dwCurrentState;
                    }
                    return 0;
                }
                finally
                {
                    CloseServiceHandle(svc);
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        public static bool IsDriverRunning()
        {
            return GetPawnIoServiceState() == SERVICE_RUNNING;
        }

        public static bool TryStartDriverService()
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, "PawnIO", SERVICE_QUERY_STATUS | SERVICE_START);
                if (svc == IntPtr.Zero) return false;
                try
                {
                    SERVICE_STATUS st;
                    if (QueryServiceStatus(svc, out st) && st.dwCurrentState == SERVICE_RUNNING)
                        return true;

                    StartServiceW(svc, 0, IntPtr.Zero);
                    for (int i = 0; i < 20; i++)
                    {
                        System.Threading.Thread.Sleep(100);
                        if (QueryServiceStatus(svc, out st) && st.dwCurrentState == SERVICE_RUNNING)
                            return true;
                    }
                    return false;
                }
                finally
                {
                    CloseServiceHandle(svc);
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        public static bool TryStopDriverService()
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, "PawnIO", SERVICE_QUERY_STATUS | SERVICE_STOP);
                if (svc == IntPtr.Zero) return true;
                try
                {
                    SERVICE_STATUS st;
                    if (QueryServiceStatus(svc, out st) && st.dwCurrentState == SERVICE_STOPPED)
                        return true;

                    ControlService(svc, SERVICE_CONTROL_STOP, out st);
                    for (int i = 0; i < 25; i++)
                    {
                        System.Threading.Thread.Sleep(100);
                        if (QueryServiceStatus(svc, out st) && st.dwCurrentState == SERVICE_STOPPED)
                            return true;
                    }
                    return false;
                }
                finally
                {
                    CloseServiceHandle(svc);
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        private static SafeFileHandle OpenDeviceHandle()
        {
            SafeFileHandle h = CreateFileW(
                "\\\\.\\GLOBALROOT\\Device\\PawnIO",
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (h == null || h.IsInvalid)
            {
                h = CreateFileW(
                    "\\\\.\\PawnIO",
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    0,
                    IntPtr.Zero);
            }
            return h;
        }

        public bool OpenAndLoadModule(string moduleFilePath, bool autoStartService)
        {
            CloseHandle();

            if (!File.Exists(moduleFilePath))
            {
                LastError = "Falta el modulo firmado: " + Path.GetFileName(moduleFilePath);
                return false;
            }

            int svcState = GetPawnIoServiceState();
            if (svcState == 0)
            {
                LastError = "El driver PawnIO no esta instalado (ejecuta Instalar_qFan.bat o baja PawnIO en pawnio.eu).";
                return false;
            }

            if (svcState != SERVICE_RUNNING)
            {
                if (!autoStartService || !TryStartDriverService())
                {
                    LastError = "El servicio PawnIO esta detenido / descargado. Pulsa 'Reconectar' para iniciarlo.";
                    return false;
                }
            }

            SafeFileHandle dev = OpenDeviceHandle();
            if (dev == null || dev.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                LastError = string.Format("No se pudo abrir el dispositivo PawnIO (Win32 {0}). Ejecuta como Administrador.", err);
                return false;
            }

            byte[] blob = File.ReadAllBytes(moduleFilePath);
            int bytesRet;
            bool ok = DeviceIoControl(dev, IOCTL_PIO_LOAD_BINARY, blob, blob.Length, null, 0, out bytesRet, IntPtr.Zero);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                dev.Dispose();
                LastError = string.Format("PawnIO rechazo {0} (Win32 {1}).", Path.GetFileName(moduleFilePath), err);
                return false;
            }

            _deviceHandle = dev;
            _consecutiveErrors = 0;
            LastError = null;
            return true;
        }

        private bool ExecuteIoctl(string fnName, ulong[] args, int argCount, out ulong outVal)
        {
            outVal = 0;
            if (!IsOpen) return false;

            // Detect if kernel service is stopping or stopped so we release handle immediately
            int state = GetPawnIoServiceState();
            if (state != SERVICE_RUNNING)
            {
                LastError = "El driver PawnIO fue detenido o desinstalado.";
                CloseHandle();
                return false;
            }

            byte[] inBuf = new byte[FN_NAME_LEN + (argCount * 8)];
            byte[] nameBytes = Encoding.ASCII.GetBytes(fnName);
            int copyLen = Math.Min(nameBytes.Length, FN_NAME_LEN - 1);
            Buffer.BlockCopy(nameBytes, 0, inBuf, 0, copyLen);

            for (int i = 0; i < argCount; i++)
            {
                byte[] cell = BitConverter.GetBytes(args[i]);
                Buffer.BlockCopy(cell, 0, inBuf, FN_NAME_LEN + (i * 8), 8);
            }

            int outBytesLen = (fnName == "ioctl_pio_read") ? 8 : 0;
            byte[] outBuf = outBytesLen > 0 ? new byte[outBytesLen] : null;
            int written;
            bool ok = DeviceIoControl(_deviceHandle, IOCTL_PIO_EXECUTE_FN, inBuf, inBuf.Length, outBuf, outBytesLen, out written, IntPtr.Zero);
            if (!ok || written != outBytesLen)
            {
                int err = Marshal.GetLastWin32Error();
                _consecutiveErrors++;
                LastError = string.Format("{0} fallo (Win32 {1})", fnName, err);
                if (_consecutiveErrors >= 3 || !IsDriverRunning())
                {
                    CloseHandle();
                }
                return false;
            }

            _consecutiveErrors = 0;
            if (outBytesLen == 8)
            {
                outVal = BitConverter.ToUInt64(outBuf, 0);
            }
            return true;
        }

        public bool ReadPortByte(ushort port, out byte value)
        {
            value = 0xFF;
            ulong res;
            if (!ExecuteIoctl("ioctl_pio_read", new ulong[] { port }, 1, out res))
                return false;
            value = (byte)(res & 0xFF);
            return true;
        }

        public bool WritePortByte(ushort port, byte value)
        {
            ulong unused;
            return ExecuteIoctl("ioctl_pio_write", new ulong[] { port, value }, 2, out unused);
        }

        public void CloseHandle()
        {
            if (_deviceHandle != null)
            {
                try { _deviceHandle.Dispose(); } catch { }
                _deviceHandle = null;
            }
        }

        public void Dispose()
        {
            CloseHandle();
        }
    }
}
