using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace ThinkFanControl
{
    /// <summary>
    /// Official PawnIOLib.dll client + Windows SCM service state monitor.
    /// Loads a temporary shadow copy of PawnIOLib.dll so the original file in
    /// C:\Program Files\PawnIO is never locked during driver updates/uninstalls,
    /// and queries SCM to detect driver stop/unload/install in real time.
    /// </summary>
    public sealed class PawnIODriver : IDisposable
    {
        private const uint SC_MANAGER_CONNECT = 0x0001;
        private const uint SERVICE_QUERY_STATUS = 0x0004;
        private const uint SERVICE_START = 0x0010;
        private const uint SERVICE_STOP = 0x0020;
        private const int SERVICE_STOPPED = 1;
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
        private static extern IntPtr LoadLibraryW(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hModule);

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

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int PawnIOOpenDelegate(out IntPtr handle);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int PawnIOLoadDelegate(IntPtr handle, byte[] blob, UIntPtr size);

        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate int PawnIOExecuteDelegate(
            IntPtr handle,
            string name,
            ulong[] input,
            UIntPtr inSize,
            [Out] ulong[] output,
            UIntPtr outSize,
            out UIntPtr returnSize);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int PawnIOCloseDelegate(IntPtr handle);

        private IntPtr _dllHandle = IntPtr.Zero;
        private IntPtr _pioHandle = IntPtr.Zero;
        private string _shadowDllPath;
        private int _consecutiveErrors = 0;

        private PawnIOOpenDelegate _open;
        private PawnIOLoadDelegate _load;
        private PawnIOExecuteDelegate _execute;
        private PawnIOCloseDelegate _close;

        public bool IsOpen
        {
            get { return _pioHandle != IntPtr.Zero; }
        }

        public string LastError { get; private set; }

        public static string FindInstalledPawnIoDll()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string local = Path.Combine(baseDir, "PawnIOLib.dll");
            if (File.Exists(local)) return local;

            string pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "PawnIOLib.dll");
            if (File.Exists(pf)) return pf;

            string pfW64 = @"C:\Program Files\PawnIO\PawnIOLib.dll";
            if (File.Exists(pfW64)) return pfW64;

            return null;
        }

        /// <summary>
        /// Returns 4 = RUNNING, 1 = STOPPED, 0 = NOT_INSTALLED.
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

        public static bool IsDriverInstalled()
        {
            return GetPawnIoServiceState() != 0 && FindInstalledPawnIoDll() != null;
        }

        public static bool IsDriverRunning()
        {
            return GetPawnIoServiceState() == SERVICE_RUNNING && FindInstalledPawnIoDll() != null;
        }

        public static bool TryStartDriverService()
        {
            return TryStartNamedService("PawnIO");
        }

        public static bool TryStopDriverService()
        {
            return TryStopNamedService("PawnIO");
        }

        public static int GetNamedServiceState(string serviceName)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return 0;
            try
            {
                IntPtr svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_STATUS);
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

        public static bool TryStartNamedService(string serviceName)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_STATUS | SERVICE_START);
                if (svc == IntPtr.Zero) return false;
                try
                {
                    SERVICE_STATUS st;
                    if (QueryServiceStatus(svc, out st) && st.dwCurrentState == SERVICE_RUNNING)
                        return true;

                    StartServiceW(svc, 0, IntPtr.Zero);
                    for (int i = 0; i < 25; i++)
                    {
                        Thread.Sleep(80);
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

        public static bool TryStopNamedService(string serviceName)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_STATUS | SERVICE_STOP);
                if (svc == IntPtr.Zero) return true;
                try
                {
                    SERVICE_STATUS st;
                    if (QueryServiceStatus(svc, out st) && st.dwCurrentState == SERVICE_STOPPED)
                        return true;

                    ControlService(svc, SERVICE_CONTROL_STOP, out st);
                    for (int i = 0; i < 25; i++)
                    {
                        Thread.Sleep(80);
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

        private bool EnsureLibraryLoaded()
        {
            string srcDll = FindInstalledPawnIoDll();
            if (srcDll == null)
            {
                CloseHandle();
                LastError = "No se encontro PawnIOLib.dll. Instala PawnIO con Instalar_qFan.bat o en pawnio.eu.";
                return false;
            }

            if (_dllHandle != IntPtr.Zero) return true;

            // Shadow-copy PawnIOLib.dll into %TEMP% so C:\Program Files\PawnIO\PawnIOLib.dll is never locked
            try
            {
                string tempDir = Path.Combine(Path.GetTempPath(), "qFan_PawnIO");
                Directory.CreateDirectory(tempDir);
                _shadowDllPath = Path.Combine(tempDir, "PawnIOLib_shadow.dll");
                File.Copy(srcDll, _shadowDllPath, true);
            }
            catch
            {
                _shadowDllPath = srcDll;
            }

            _dllHandle = LoadLibraryW(_shadowDllPath);
            if (_dllHandle == IntPtr.Zero)
            {
                _dllHandle = LoadLibraryW(srcDll);
            }

            if (_dllHandle == IntPtr.Zero)
            {
                LastError = "No se pudo cargar PawnIOLib.dll (Win32 " + Marshal.GetLastWin32Error() + ").";
                return false;
            }

            _open = GetExport<PawnIOOpenDelegate>("pawnio_open");
            _load = GetExport<PawnIOLoadDelegate>("pawnio_load");
            _execute = GetExport<PawnIOExecuteDelegate>("pawnio_execute");
            _close = GetExport<PawnIOCloseDelegate>("pawnio_close");

            if (_open == null || _load == null || _execute == null || _close == null)
            {
                LastError = "PawnIOLib.dll no exporta las funciones oficiales de PawnIO.";
                UnloadLibrary();
                return false;
            }

            return true;
        }

        private T GetExport<T>(string name) where T : class
        {
            IntPtr ptr = GetProcAddress(_dllHandle, name);
            if (ptr == IntPtr.Zero) return null;
            return Marshal.GetDelegateForFunctionPointer(ptr, typeof(T)) as T;
        }

        public bool OpenAndLoadModule(string moduleFilePath, bool autoStartService)
        {
            CloseHandle();

            if (!File.Exists(moduleFilePath))
            {
                LastError = "Falta modulo firmado: " + Path.GetFileName(moduleFilePath);
                return false;
            }

            int svcState = GetPawnIoServiceState();
            if (svcState == 0)
            {
                LastError = "El servicio PawnIO no esta instalado (usa Instalar_qFan.bat).";
                return false;
            }

            if (svcState != SERVICE_RUNNING)
            {
                if (!autoStartService || !TryStartDriverService())
                {
                    LastError = "El servicio PawnIO esta detenido. Pulsa 'Reconectar' para iniciarlo.";
                    return false;
                }
            }

            if (!EnsureLibraryLoaded())
            {
                return false;
            }

            IntPtr h;
            int hr = _open(out h);
            if (hr < 0 || h == IntPtr.Zero)
            {
                // pawnio_open also fails if service stopped right before open; try starting once if requested
                if (autoStartService && TryStartDriverService())
                {
                    hr = _open(out h);
                }
            }

            if (hr < 0 || h == IntPtr.Zero)
            {
                LastError = string.Format("pawnio_open fallo (0x{0:X8}). Ejecuta qFan como Administrador.", hr);
                return false;
            }

            byte[] blob = File.ReadAllBytes(moduleFilePath);
            hr = _load(h, blob, new UIntPtr((uint)blob.Length));
            if (hr < 0)
            {
                try { _close(h); } catch { }
                LastError = string.Format("Modulo {0} no compatible con este equipo (0x{1:X8}).", Path.GetFileName(moduleFilePath), hr);
                return false;
            }

            _pioHandle = h;
            _consecutiveErrors = 0;
            LastError = null;
            return true;
        }

        private bool CheckHealthBeforeIo()
        {
            if (_pioHandle == IntPtr.Zero) return false;

            // Detect immediately if PawnIO was uninstalled or kernel service stopped
            if (GetPawnIoServiceState() != SERVICE_RUNNING || FindInstalledPawnIoDll() == null)
            {
                LastError = "El driver PawnIO fue detenido o desinstalado.";
                UnloadLibrary();
                return false;
            }
            return true;
        }

        public bool ReadPortByte(ushort port, out byte value)
        {
            value = 0xFF;
            if (!CheckHealthBeforeIo()) return false;

            ulong[] inp = new ulong[] { port };
            ulong[] outp = new ulong[1];
            UIntPtr retSize;
            int hr = _execute(_pioHandle, "ioctl_pio_read", inp, new UIntPtr(1), outp, new UIntPtr(1), out retSize);
            if (hr < 0)
            {
                _consecutiveErrors++;
                LastError = string.Format("ioctl_pio_read(0x{0:X}) fallo: 0x{1:X8}", port, hr);
                if (_consecutiveErrors >= 3 || !IsDriverRunning())
                {
                    UnloadLibrary();
                }
                return false;
            }

            _consecutiveErrors = 0;
            value = (byte)(outp[0] & 0xFF);
            return true;
        }

        public bool WritePortByte(ushort port, byte value)
        {
            if (!CheckHealthBeforeIo()) return false;

            ulong[] inp = new ulong[] { port, value };
            ulong[] outp = new ulong[1];
            UIntPtr retSize;
            int hr = _execute(_pioHandle, "ioctl_pio_write", inp, new UIntPtr(2), outp, UIntPtr.Zero, out retSize);
            if (hr < 0)
            {
                _consecutiveErrors++;
                LastError = string.Format("ioctl_pio_write(0x{0:X}, 0x{1:X2}) fallo: 0x{2:X8}", port, value, hr);
                if (_consecutiveErrors >= 3 || !IsDriverRunning())
                {
                    UnloadLibrary();
                }
                return false;
            }

            _consecutiveErrors = 0;
            return true;
        }

        public void CloseHandle()
        {
            if (_pioHandle != IntPtr.Zero && _close != null)
            {
                try { _close(_pioHandle); } catch { }
                _pioHandle = IntPtr.Zero;
            }
        }

        public void UnloadLibrary()
        {
            CloseHandle();
            _open = null;
            _load = null;
            _execute = null;
            _close = null;
            if (_dllHandle != IntPtr.Zero)
            {
                try { FreeLibrary(_dllHandle); } catch { }
                _dllHandle = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            UnloadLibrary();
        }
    }
}
