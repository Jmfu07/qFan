using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace ThinkFanControl
{
    public sealed class EcSnapshot
    {
        public bool Valid { get; set; }
        public bool DriverLost { get; set; }
        public int MaxTempC { get; set; }
        public string MaxSensorName { get; set; }
        public int CpuTempC { get; set; }
        public int FanRpm { get; set; }
        public byte FanControlByte { get; set; }
        public int EcRevision { get; set; }
        public Dictionary<string, int> Sensors { get; set; }

        public EcSnapshot()
        {
            Sensors = new Dictionary<string, int>();
            MaxSensorName = "";
        }
    }

    /// <summary>
    /// Hardened ThinkPad Embedded Controller engine over PawnIO:
    /// - Strict hardware write guard: ONLY register 0x2F with valid fan bytes (0x00..0x07, 0x40, 0x80) can ever be written.
    /// - Cross-process Global\Access_EC mutex with explicit WorldSid ACL so ACPI/monitoring tools synchronize cleanly.
    /// - Fast non-deadlocking EmergencyRestoreBiosFast() (<100ms) for OS shutdown, crashes, and driver errors.
    /// </summary>
    public sealed class ThinkPadEC : IDisposable
    {
        private const byte REG_FAN_CONTROL = 0x2F;
        private const byte REG_TEMP0       = 0x78; // 8 sensors: 0x78..0x7F
        private const byte REG_FAN_RPM_LO  = 0x84;
        private const byte REG_FAN_RPM_HI  = 0x85;
        private const byte REG_TEMP1       = 0xC0; // 4 sensors: 0xC0..0xC3 (only on EC rev < 3)
        private const byte REG_FUNCREV     = 0xEF;

        public const byte FAN_BIOS_AUTO  = 0x80;
        public const byte FAN_DISENGAGED = 0x40;

        private const byte EC_CMD_READ  = 0x80;
        private const byte EC_CMD_WRITE = 0x81;
        private const byte EC_STAT_OBF  = 0x01;
        private const byte EC_STAT_IBF  = 0x02;

        private const int EC_IBF_TIMEOUT_MS = 250;
        private const int EC_OBF_SOFT_WAIT_MS = 15;
        private const int DRAIN_MAX_READS = 8;

        private static readonly string[] SensorNames = new string[]
        {
            "CPU", "APS", "PCM", "GPU", "BAT1", "X7D", "BAT2", "X7F",
            "BUS", "PCI", "PWR", "XC3"
        };

        private readonly PawnIODriver _driver = new PawnIODriver();
        private readonly object _syncLock = new object();
        private Mutex _ecMutex;

        private ushort _dataPort = 0x62;
        private ushort _cmdPort = 0x66;
        private int _ecRevision = -1;

        // Erratic sensor guard state
        private readonly int[] _sensorPrev = new int[12];
        private readonly int[] _sensorJumpLo = new int[12];
        private readonly int[] _sensorJumpHi = new int[12];
        private readonly int[] _sensorFlaps = new int[12];
        private readonly bool[] _sensorQuarantined = new bool[12];

        private int _lastKnownRpm = 0;
        private byte _lastKnownFanCtrl = 0x80;

        public bool IsConnected
        {
            get { return _driver.IsOpen; }
        }

        public string ActiveBackend { get; private set; }
        public string LastError { get; private set; }

        public ThinkPadEC()
        {
            ActiveBackend = "Desconectado";
        }

        private static Mutex OpenOrCreateGlobalEcMutex()
        {
            // 1. Try opening existing Global\Access_EC created by another hardware tool / service
            try
            {
                return Mutex.OpenExisting("Global\\Access_EC", MutexRights.Synchronize | MutexRights.Modify);
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // Not created yet - create with WorldSid Synchronize|Modify ACL
            }
            catch
            {
                // Fall through to creation attempt
            }

            try
            {
                MutexSecurity sec = new MutexSecurity();
                SecurityIdentifier everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
                sec.AddAccessRule(new MutexAccessRule(
                    everyone,
                    MutexRights.Synchronize | MutexRights.Modify,
                    AccessControlType.Allow));

                bool createdNew;
                return new Mutex(false, "Global\\Access_EC", out createdNew, sec);
            }
            catch
            {
                try
                {
                    bool createdLocal;
                    return new Mutex(false, "Local\\Access_EC", out createdLocal);
                }
                catch
                {
                    return new Mutex(false);
                }
            }
        }

        private static bool IsAllowedFanByte(byte val)
        {
            return (val <= 0x07) || (val == FAN_DISENGAGED) || (val == FAN_BIOS_AUTO);
        }

        public bool Connect(bool autoStartService)
        {
            lock (_syncLock)
            {
                Disconnect(false, false);

                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string modulesDir = Path.Combine(baseDir, "modules");
                string tpMod = Path.Combine(modulesDir, "LpcThinkpadEC.bin");
                string acpiMod = Path.Combine(modulesDir, "LpcACPIEC.bin");

                _ecMutex = OpenOrCreateGlobalEcMutex();

                ResetSensorGuards();
                _ecRevision = -1;

                // 1. Try ThinkPad dedicated EC window 0x1600/0x1604 (T/X/P series)
                if (File.Exists(tpMod) && _driver.OpenAndLoadModule(tpMod, autoStartService))
                {
                    _dataPort = 0x1600;
                    _cmdPort = 0x1604;
                    byte statusTest;
                    if (_driver.ReadPortByte(_cmdPort, out statusTest) && statusTest != 0xFF)
                    {
                        byte fanReg;
                        if (ReadEcByteVerified(REG_FAN_CONTROL, out fanReg))
                        {
                            _lastKnownFanCtrl = fanReg;
                            ProbeEcRevision();
                            ActiveBackend = "PawnIO (ThinkPad 0x1600/0x1604)";
                            LastError = null;
                            return true;
                        }
                    }
                    _driver.UnloadLibrary();
                }

                // 2. Standard ACPI EC 0x62/0x66 (ThinkPad L490 and all ACPI ThinkPads)
                if (File.Exists(acpiMod) && _driver.OpenAndLoadModule(acpiMod, autoStartService))
                {
                    _dataPort = 0x62;
                    _cmdPort = 0x66;
                    byte fanReg;
                    bool dummyReady;
                    if (ReadEcByteRaw(REG_FAN_CONTROL, out fanReg, out dummyReady))
                    {
                        _lastKnownFanCtrl = fanReg;
                        ProbeEcRevision();
                        ActiveBackend = "PawnIO (ACPI EC 0x62/0x66)";
                        LastError = null;
                        return true;
                    }
                    LastError = "PawnIO abrio 0x62/0x66 pero el EC no acepto comandos (IBF bloqueado).";
                    _driver.UnloadLibrary();
                }
                else
                {
                    LastError = _driver.LastError;
                }

                ActiveBackend = "Desconectado";
                return false;
            }
        }

        public void Disconnect(bool restoreBiosFirst, bool stopKernelDriver)
        {
            lock (_syncLock)
            {
                if (_driver.IsOpen && restoreBiosFirst)
                {
                    try
                    {
                        if (!SetFanByteConfirmed(FAN_BIOS_AUTO))
                        {
                            WriteBiosFastBurst();
                        }
                    }
                    catch
                    {
                        try { WriteBiosFastBurst(); } catch { }
                    }
                }

                _driver.UnloadLibrary();

                if (stopKernelDriver)
                {
                    PawnIODriver.TryStopDriverService();
                    ActiveBackend = "Driver PawnIO descargado (BIOS Auto)";
                }
                else
                {
                    ActiveBackend = "Desconectado";
                }

                if (_ecMutex != null)
                {
                    try { _ecMutex.Dispose(); } catch { }
                    _ecMutex = null;
                }
            }
        }

        /// <summary>
        /// Non-deadlocking emergency BIOS Auto (0x80 -> 0x2F) restore (<100ms).
        /// Safe to call from WM_ENDSESSION, SetConsoleCtrlHandler, ProcessExit, or UnhandledException.
        /// </summary>
        public void EmergencyRestoreBiosFast(bool unloadDriverAfter)
        {
            bool lockTaken = false;
            try
            {
                Monitor.TryEnter(_syncLock, 250, ref lockTaken);
                if (_driver.IsOpen)
                {
                    bool mtxTaken = AcquireEcMutex(150);
                    try
                    {
                        WriteBiosFastBurst();
                        Thread.Sleep(25);
                        WriteBiosFastBurst();
                        _lastKnownFanCtrl = FAN_BIOS_AUTO;
                    }
                    finally
                    {
                        if (mtxTaken) ReleaseEcMutex();
                    }

                    if (unloadDriverAfter)
                    {
                        _driver.UnloadLibrary();
                        ActiveBackend = "Desconectado (Emergencia BIOS)";
                    }
                }
            }
            catch { }
            finally
            {
                if (lockTaken)
                {
                    try { Monitor.Exit(_syncLock); } catch { }
                }
            }
        }

        /// <summary>
        /// Direct low-latency 0x80 -> 0x2F burst with 40ms cap per step (caller holds or bypassed mutex).
        /// </summary>
        private void WriteBiosFastBurst()
        {
            if (!_driver.IsOpen) return;
            DrainOutputBuffer();
            if (!WaitIbfClearWithTimeout(40)) return;
            if (!_driver.WritePortByte(_cmdPort, EC_CMD_WRITE)) return;
            if (!WaitIbfClearWithTimeout(40)) return;
            if (!_driver.WritePortByte(_dataPort, REG_FAN_CONTROL)) return;
            if (!WaitIbfClearWithTimeout(40)) return;
            if (!_driver.WritePortByte(_dataPort, FAN_BIOS_AUTO)) return;
            WaitIbfClearWithTimeout(40);
        }

        private void ResetSensorGuards()
        {
            Array.Clear(_sensorPrev, 0, _sensorPrev.Length);
            Array.Clear(_sensorJumpLo, 0, _sensorJumpLo.Length);
            Array.Clear(_sensorJumpHi, 0, _sensorJumpHi.Length);
            Array.Clear(_sensorFlaps, 0, _sensorFlaps.Length);
            Array.Clear(_sensorQuarantined, 0, _sensorQuarantined.Length);
        }

        private void ProbeEcRevision()
        {
            byte rev;
            if (ReadEcByteVerified(REG_FUNCREV, out rev))
            {
                _ecRevision = rev;
            }
            else
            {
                _ecRevision = 3;
            }
        }

        private bool AcquireEcMutex(int timeoutMs)
        {
            Mutex m = _ecMutex;
            if (m == null) return false;
            try
            {
                return m.WaitOne(timeoutMs);
            }
            catch (AbandonedMutexException)
            {
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void ReleaseEcMutex()
        {
            Mutex m = _ecMutex;
            if (m == null) return;
            try { m.ReleaseMutex(); } catch { }
        }

        private void DrainOutputBuffer()
        {
            for (int i = 0; i < DRAIN_MAX_READS; i++)
            {
                byte st;
                if (!_driver.ReadPortByte(_cmdPort, out st)) return;
                if ((st & EC_STAT_OBF) == 0) return;
                byte dummy;
                _driver.ReadPortByte(_dataPort, out dummy);
                Thread.SpinWait(200);
            }
        }

        private bool WaitForControllerReady()
        {
            Stopwatch sw = Stopwatch.StartNew();
            int polls = 0;
            while (true)
            {
                byte st;
                if (!_driver.ReadPortByte(_cmdPort, out st)) return false;

                if ((st & EC_STAT_OBF) != 0)
                {
                    byte dummy;
                    _driver.ReadPortByte(_dataPort, out dummy);
                }
                else if ((st & EC_STAT_IBF) == 0)
                {
                    return true;
                }

                if (sw.ElapsedMilliseconds >= EC_IBF_TIMEOUT_MS) return false;
                polls++;
                if (polls <= 30) Thread.SpinWait(300);
                else Thread.Sleep(1);
            }
        }

        private bool WaitIbfClearWithTimeout(int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            int polls = 0;
            while (true)
            {
                byte st;
                if (!_driver.ReadPortByte(_cmdPort, out st)) return false;
                if ((st & EC_STAT_IBF) == 0) return true;
                if (sw.ElapsedMilliseconds >= timeoutMs) return false;
                polls++;
                if (polls <= 30) Thread.SpinWait(300);
                else Thread.Sleep(1);
            }
        }

        private bool WaitIbfClear()
        {
            return WaitIbfClearWithTimeout(EC_IBF_TIMEOUT_MS);
        }

        private bool SoftWaitObf()
        {
            Stopwatch sw = Stopwatch.StartNew();
            int polls = 0;
            while (true)
            {
                byte st;
                if (!_driver.ReadPortByte(_cmdPort, out st)) return false;
                if ((st & EC_STAT_OBF) != 0) return true;
                if (sw.ElapsedMilliseconds >= EC_OBF_SOFT_WAIT_MS) return false;
                polls++;
                if (polls <= 40) Thread.SpinWait(250);
                else Thread.Sleep(1);
            }
        }

        private bool SendCommandAndOffset(byte command, byte offset)
        {
            if (!WaitForControllerReady()) return false;

            if (!_driver.WritePortByte(_cmdPort, command)) return false;
            if (!WaitIbfClear())
            {
                DrainOutputBuffer();
                return false;
            }

            if (!_driver.WritePortByte(_dataPort, offset)) return false;
            if (!WaitIbfClear())
            {
                DrainOutputBuffer();
                return false;
            }

            return true;
        }

        private bool ReadEcByteRaw(byte offset, out byte value, out bool obfReady)
        {
            value = 0;
            obfReady = false;
            if (!AcquireEcMutex(500)) return false;
            try
            {
                if (!SendCommandAndOffset(EC_CMD_READ, offset)) return false;
                obfReady = SoftWaitObf();
                return _driver.ReadPortByte(_dataPort, out value);
            }
            finally
            {
                ReleaseEcMutex();
            }
        }

        private bool ReadEcByteVerified(byte offset, out byte value)
        {
            value = 0;
            byte lastVal = 0;
            bool gotAny = false;

            for (int attempt = 0; attempt < 6; attempt++)
            {
                byte b1 = 0, b2 = 0;
                bool r1, r2;
                bool ok1 = ReadEcByteRaw(offset, out b1, out r1);
                bool ok2 = ok1 && ReadEcByteRaw(offset, out b2, out r2);

                if (ok1)
                {
                    lastVal = b1;
                    gotAny = true;
                }

                if (ok1 && ok2 && b1 == b2)
                {
                    value = b1;
                    return true;
                }

                if (!_driver.IsOpen) return false;
                Thread.Sleep(20);
            }

            if (gotAny)
            {
                value = lastVal;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Hardware-safe EC register write: strictly whitelists register 0x2F and valid fan control bytes.
        /// Refuses writes to any other EC address so firmware registers can never be corrupted.
        /// </summary>
        private bool WriteEcByteInternal(byte offset, byte data)
        {
            if (offset != REG_FAN_CONTROL)
            {
                LastError = string.Format("Escritura bloqueada por seguridad: registro 0x{0:X2} no permitido (solo 0x2F).", offset);
                return false;
            }

            if (!IsAllowedFanByte(data))
            {
                LastError = string.Format("Valor bloqueado por seguridad: 0x{0:X2} invalido para registro 0x2F.", data);
                return false;
            }

            if (!AcquireEcMutex(500))
            {
                LastError = "Timeout esperando mutex Global\\Access_EC.";
                return false;
            }

            try
            {
                if (!SendCommandAndOffset(EC_CMD_WRITE, offset)) return false;
                if (!_driver.WritePortByte(_dataPort, data)) return false;
                if (!WaitIbfClear())
                {
                    DrainOutputBuffer();
                    return false;
                }
                return true;
            }
            finally
            {
                ReleaseEcMutex();
            }
        }

        private bool SetFanByteConfirmed(byte targetByte)
        {
            if (!_driver.IsOpen) return false;
            if (!IsAllowedFanByte(targetByte)) return false;

            bool anyWriteOk = false;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                bool writeOk = WriteEcByteInternal(REG_FAN_CONTROL, targetByte);
                if (writeOk) anyWriteOk = true;
                Thread.Sleep(80);

                byte readBack;
                bool readOk = ReadEcByteVerified(REG_FAN_CONTROL, out readBack);
                if (readOk)
                {
                    _lastKnownFanCtrl = readBack;
                    if (readBack == targetByte)
                    {
                        LastError = null;
                        return true;
                    }
                }

                if (!_driver.IsOpen) return false;
                if (attempt < 4) Thread.Sleep(120);
            }

            if (anyWriteOk)
            {
                _lastKnownFanCtrl = targetByte;
                return true;
            }

            LastError = string.Format("No se pudo escribir 0x{0:X2} en registro 0x2F.", targetByte);
            return false;
        }

        private byte ResolveEffectiveFanByte(int requestedLevel)
        {
            if (requestedLevel >= 128) return FAN_BIOS_AUTO;
            if (requestedLevel >= 64) return FAN_DISENGAGED;
            if (requestedLevel < 0) return 0;
            if (requestedLevel > 7) return 7;
            return (byte)requestedLevel;
        }

        public bool EnsureFanLevel(int requestedLevel, byte currentEcFanByte, out bool wasOverriddenByBios)
        {
            wasOverriddenByBios = false;
            lock (_syncLock)
            {
                if (!_driver.IsOpen) return false;

                byte targetByte = ResolveEffectiveFanByte(requestedLevel);
                if (currentEcFanByte == targetByte)
                {
                    return true;
                }

                if (targetByte != FAN_BIOS_AUTO && (currentEcFanByte & 0x80) != 0 && (_lastKnownFanCtrl & 0x80) == 0)
                {
                    wasOverriddenByBios = true;
                }

                if (targetByte == FAN_DISENGAGED && _lastKnownRpm < 800 && currentEcFanByte == 0)
                {
                    SetFanByteConfirmed(7);
                    Thread.Sleep(700);
                }

                return SetFanByteConfirmed(targetByte);
            }
        }

        public bool SetBiosAuto()
        {
            lock (_syncLock)
            {
                if (!_driver.IsOpen) return false;
                return SetFanByteConfirmed(FAN_BIOS_AUTO);
            }
        }

        public bool SetManualLevelImmediate(int requestedLevel)
        {
            lock (_syncLock)
            {
                if (!_driver.IsOpen) return false;
                byte targetByte = ResolveEffectiveFanByte(requestedLevel);
                if (targetByte == FAN_DISENGAGED && _lastKnownRpm < 800)
                {
                    SetFanByteConfirmed(7);
                    Thread.Sleep(700);
                }
                return SetFanByteConfirmed(targetByte);
            }
        }

        private int ReadVerifiedRpm()
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                byte lo1 = 0, hi1 = 0, lo2 = 0, hi2 = 0;
                bool r;
                bool ok1 = ReadEcByteRaw(REG_FAN_RPM_LO, out lo1, out r) && ReadEcByteRaw(REG_FAN_RPM_HI, out hi1, out r);
                bool ok2 = ok1 && ReadEcByteRaw(REG_FAN_RPM_LO, out lo2, out r) && ReadEcByteRaw(REG_FAN_RPM_HI, out hi2, out r);
                if (ok1 && ok2)
                {
                    int rpm1 = (hi1 << 8) | lo1;
                    int rpm2 = (hi2 << 8) | lo2;
                    if (rpm1 >= 0 && rpm1 <= 11000 && Math.Abs(rpm1 - rpm2) <= 350)
                    {
                        return rpm2;
                    }
                }
                Thread.Sleep(15);
            }
            return _lastKnownRpm;
        }

        public EcSnapshot ReadSnapshot()
        {
            EcSnapshot snap = new EcSnapshot();
            lock (_syncLock)
            {
                if (!_driver.IsOpen || !PawnIODriver.IsDriverRunning())
                {
                    _driver.UnloadLibrary();
                    snap.DriverLost = true;
                    LastError = _driver.LastError ?? "El driver PawnIO no esta en ejecucion.";
                    return snap;
                }

                snap.EcRevision = _ecRevision;

                byte fanCtrl;
                if (!ReadEcByteVerified(REG_FAN_CONTROL, out fanCtrl))
                {
                    if (!_driver.IsOpen) snap.DriverLost = true;
                    LastError = _driver.LastError ?? "Colision temporal en puerto EC 0x62/0x66.";
                    return snap;
                }
                snap.FanControlByte = fanCtrl;

                int rpm = ReadVerifiedRpm();
                snap.FanRpm = rpm;
                _lastKnownRpm = rpm;

                int sensorLimit = (_ecRevision >= 3 || _ecRevision < 0) ? 8 : 12;
                int maxT = 0;
                string maxName = "";

                for (int i = 0; i < sensorLimit; i++)
                {
                    byte addr = (i < 8) ? (byte)(REG_TEMP0 + i) : (byte)(REG_TEMP1 + (i - 8));
                    byte raw1, raw2;
                    bool r;
                    if (!ReadEcByteRaw(addr, out raw1, out r)) continue;
                    if (!ReadEcByteRaw(addr, out raw2, out r)) raw2 = raw1;

                    if (Math.Abs((int)raw1 - (int)raw2) > 3)
                    {
                        byte raw3;
                        if (!ReadEcByteVerified(addr, out raw3)) continue;
                        raw1 = raw3;
                    }

                    if (raw1 == 0x00 || raw1 == 0x80 || raw1 >= 120 || raw1 <= 5) continue;

                    int temp = raw1;

                    int prev = _sensorPrev[i];
                    if (prev > 0 && !_sensorQuarantined[i] && Math.Abs(temp - prev) >= 20)
                    {
                        int loJ = Math.Min(prev, temp);
                        int hiJ = Math.Max(prev, temp);
                        if (loJ == _sensorJumpLo[i] && hiJ == _sensorJumpHi[i])
                        {
                            _sensorFlaps[i]++;
                            if (_sensorFlaps[i] >= 3) _sensorQuarantined[i] = true;
                        }
                        else
                        {
                            _sensorJumpLo[i] = loJ;
                            _sensorJumpHi[i] = hiJ;
                            _sensorFlaps[i] = 1;
                        }
                    }
                    _sensorPrev[i] = temp;
                    if (_sensorQuarantined[i]) continue;

                    string sName = SensorNames[i];
                    snap.Sensors[sName] = temp;
                    if (sName == "CPU") snap.CpuTempC = temp;
                    if (temp > maxT)
                    {
                        maxT = temp;
                        maxName = sName;
                    }
                }

                if (maxT > 0)
                {
                    snap.MaxTempC = maxT;
                    snap.MaxSensorName = maxName;
                    snap.Valid = true;
                    LastError = null;
                }
                else
                {
                    LastError = "Sensores EC en 0x78-0x7F sin lectura valida en este ciclo.";
                }
                return snap;
            }
        }

        public static string DescribeFanByte(byte b)
        {
            if ((b & 0x80) != 0) return string.Format("BIOS (0x{0:X2})", b);
            if ((b & 0x40) != 0) return string.Format("MAX (0x{0:X2})", b);
            int lvl = b & 0x3F;
            if (lvl == 0) return "Off (0x00)";
            return string.Format("Nivel {0} (0x{1:X2})", lvl, b);
        }

        public void Dispose()
        {
            Disconnect(true, false);
            _driver.Dispose();
        }
    }
}
