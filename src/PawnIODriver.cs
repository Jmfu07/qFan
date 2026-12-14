using System;
using System.IO;
using System.Runtime.InteropServices;

namespace ThinkFanControl
{
    /// <summary>
    /// Dynamic wrapper for PawnIOLib.dll (official WHQL-signed PawnIO driver interface).
    /// Searches local directory, C:\Program Files\PawnIO, and System PATH.
    /// </summary>
    public sealed class PawnIODriver : IDisposable
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hModule);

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

        private PawnIOOpenDelegate _open;
        private PawnIOLoadDelegate _load;
        private PawnIOExecuteDelegate _execute;
        private PawnIOCloseDelegate _close;

        public bool IsOpen { get { return _pioHandle != IntPtr.Zero; } }
        public string LoadedLibraryPath { get; private set; }
        public string LastError { get; private set; }

        public bool TryLoadLibrary()
        {
            if (_dllHandle != IntPtr.Zero) return true;

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates = new string[]
            {
                Path.Combine(baseDir, "PawnIOLib.dll"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "PawnIOLib.dll"),
                "PawnIOLib.dll"
            };

            foreach (string path in candidates)
            {
                IntPtr h = LoadLibrary(path);
                if (h != IntPtr.Zero)
                {
                    _dllHandle = h;
                    LoadedLibraryPath = path;
                    break;
                }
            }

            if (_dllHandle == IntPtr.Zero)
            {
                LastError = "No se encontro PawnIOLib.dll. Instala PawnIO desde https://pawnio.eu/";
                return false;
            }

            _open = GetExport<PawnIOOpenDelegate>("pawnio_open");
            _load = GetExport<PawnIOLoadDelegate>("pawnio_load");
            _execute = GetExport<PawnIOExecuteDelegate>("pawnio_execute");
            _close = GetExport<PawnIOCloseDelegate>("pawnio_close");

            if (_open == null || _load == null || _execute == null || _close == null)
            {
                LastError = "PawnIOLib.dll no contiene las funciones esperadas.";
                CloseLibrary();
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

        public bool OpenAndLoadModule(string moduleFilePath)
        {
            CloseHandle();

            if (!TryLoadLibrary()) return false;

            if (!File.Exists(moduleFilePath))
            {
                LastError = "No se encontro el modulo firmado: " + moduleFilePath;
                return false;
            }

            int hr = _open(out _pioHandle);
            if (hr < 0 || _pioHandle == IntPtr.Zero)
            {
                _pioHandle = IntPtr.Zero;
                LastError = string.Format("pawnio_open fallo (0x{0:X8}). Verifica permisos de Administrador y que el servicio PawnIO este activo.", hr);
                return false;
            }

            byte[] blob = File.ReadAllBytes(moduleFilePath);
            hr = _load(_pioHandle, blob, new UIntPtr((uint)blob.Length));
            if (hr < 0)
            {
                LastError = string.Format("pawnio_load fallo para {0} (0x{1:X8}).", Path.GetFileName(moduleFilePath), hr);
                CloseHandle();
                return false;
            }

            LastError = null;
            return true;
        }

        public bool ReadPortByte(ushort port, out byte value)
        {
            value = 0xFF;
            if (!IsOpen) return false;

            ulong[] inp = new ulong[] { port };
            ulong[] outp = new ulong[1];
            UIntPtr retSize;
            int hr = _execute(_pioHandle, "ioctl_pio_read", inp, new UIntPtr(1), outp, new UIntPtr(1), out retSize);
            if (hr < 0)
            {
                LastError = string.Format("ioctl_pio_read(0x{0:X}) fallo: 0x{1:X8}", port, hr);
                return false;
            }
            value = (byte)(outp[0] & 0xFF);
            return true;
        }

        public bool WritePortByte(ushort port, byte value)
        {
            if (!IsOpen) return false;

            ulong[] inp = new ulong[] { port, value };
            ulong[] outp = new ulong[1];
            UIntPtr retSize;
            int hr = _execute(_pioHandle, "ioctl_pio_write", inp, new UIntPtr(2), outp, UIntPtr.Zero, out retSize);
            if (hr < 0)
            {
                LastError = string.Format("ioctl_pio_write(0x{0:X}, 0x{1:X2}) fallo: 0x{2:X8}", port, value, hr);
                return false;
            }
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

        private void CloseLibrary()
        {
            CloseHandle();
            if (_dllHandle != IntPtr.Zero)
            {
                try { FreeLibrary(_dllHandle); } catch { }
                _dllHandle = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            CloseLibrary();
        }
    }
}
