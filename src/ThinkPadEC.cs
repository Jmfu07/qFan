using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
    /// ThinkPad Embedded Controller engine modeled directly after TPFanCtrl2:
    /// - Primary: LpcThinkpadEC (0x1600 data / 0x1604 ctrl) to avoid acpi.sys collisions
    /// - Fallback: LpcACPIEC (0x62 data / 0x66 ctrl)
    /// - Sleep(10) EC waits so LPC bus is never starved
    /// - EC functional revision check (0xEF >= 3 skips 0xC0-0xC3 non-temperature registers!)
    /// - Erratic sensor quarantine (20 C flapping guard)
    /// - Confirmed fan writes with Sleep(100) readback & Level 7 -> 64 spin-up staircase
    /// </summary>
    public sealed class ThinkPadEC : IDisposable
    {
        private const byte REG_FAN_CONTROL = 0x2F;
        private const byte REG_FAN_SWITCH  = 0x31;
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

        private const int EC_SLEEP_MS = 10;
        private const int EC_TIMEOUT_MS = 1000;
        private const int DRAIN_MAX_READS = 8;

        private static readonly string[] SensorNames = new string[]
        {
            "CPU", "APS", "PCM", "GPU", "BAT1", "X7D", "BAT2", "X7F",
            "BUS", "PCI", "PWR", "XC3"
        };

        private readonly PawnIODriver _driver = new PawnIODriver();
        private readonly object _syncLock = new object();
        private Mutex _ecMutex;

        private ushort _dataPort = 0x1600;
        private ushort _cmdPort = 0x1604;
        private int _ecRevision = -1;

        // Erratic sensor guard state
        private readonly int[] _sensorPrev = new int[12];
        private readonly int[] _sensorJumpLo = new int[12];
        private readonly int[] _sensorJumpHi = new int[12];
        private readonly int[] _sensorFlaps = new int[12];
        private readonly bool[] _sensorQuarantined = new bool[12];

        // Level 7 -> 64 spin-up tracking
        private int _lastKnownRpm = 0;
        private byte _lastKnownFanCtrl = 0x80;
        private long _level7StartMs = 0;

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

        public bool Connect(bool autoStartService)
        {
            lock (_syncLock)
            {
                Disconnect(false, false);

                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string modulesDir = Path.Combine(baseDir, "modules");
                string tpMod = Path.Combine(modulesDir, "LpcThinkpadEC.bin");
                string acpiMod = Path.Combine(modulesDir, "LpcACPIEC.bin");

                try
                {
                    bool created;
                    _ecMutex = new Mutex(false, "Global\\Access_EC", out created);
                }
                catch
                {
                    _ecMutex = null;
                }

                ResetSensorGuards();
                _ecRevision = -1;

                // 1. Primary: ThinkPad dedicated EC window 0x1600/0x1604 (zero acpi.sys contention!)
                if (File.Exists(tpMod) && _driver.OpenAndLoadModule(tpMod, autoStartService))
                {
                    _dataPort = 0x1600;
                    _cmdPort = 0x1604;
                    byte statusTest;
                    if (_driver.ReadPortByte(_cmdPort, out statusTest) && statusTest != 0xFF)
                    {
                        byte fanReg;
                        if (ReadEcByteInternal(REG_FAN_CONTROL, out fanReg))
                        {
                            _lastKnownFanCtrl = fanReg;
                            ProbeEcRevision();
                            ActiveBackend = "PawnIO (ThinkPad 0x1600/0x1604)";
                            LastError = null;
                            return true;
                        }
                    }
                    _driver.CloseHandle();
                }

                // 2. Fallback: Classic ACPI EC 0x62/0x66
                if (File.Exists(acpiMod) && _driver.OpenAndLoadModule(acpiMod, autoStartService))
                {
                    _dataPort = 0x62;
                    _cmdPort = 0x66;
                    byte fanReg;
                    if (ReadEcByteInternal(REG_FAN_CONTROL, out fanReg))
                    {
                        _lastKnownFanCtrl = fanReg;
                        ProbeEcRevision();
                        ActiveBackend = "PawnIO (ACPI EC 0x62/0x66)";
                        LastError = null;
                        return true;
                    }
                    LastError = "PawnIO cargo LpcACPIEC pero el EC no respondio en 0x62/0x66.";
                    _driver.CloseHandle();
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
                    try { SetFanByteConfirmed(FAN_BIOS_AUTO); } catch { }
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
            if (ReadEcByteInternal(REG_FUNCREV, out rev))
            {
                _ecRevision = rev;
            }
            else
            {
                _ecRevision = 0;
            }
        }

        private bool AcquireEcMutex()
        {
            if (_ecMutex == null) return true;
            try
            {
                return _ecMutex.WaitOne(1000);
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
            if (_ecMutex == null) return;
            try { _ecMutex.ReleaseMutex(); } catch { }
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
                Thread.Sleep(EC_SLEEP_MS);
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

                if (sw.ElapsedMilliseconds >= EC_TIMEOUT_MS) return false;
                polls++;
                if (polls <= 25) Thread.SpinWait(400);
                else Thread.Sleep(2);
            }
        }

        private bool WaitIbfClear()
        {
            Stopwatch sw = Stopwatch.StartNew();
            int polls = 0;
            while (true)
            {
                byte st;
                if (!_driver.ReadPortByte(_cmdPort, out st)) return false;
                if ((st & EC_STAT_IBF) == 0) return true;
                if (sw.ElapsedMilliseconds >= EC_TIMEOUT_MS) return false;
                polls++;
                if (polls <= 25) Thread.SpinWait(400);
                else Thread.Sleep(2);
            }
        }

        private bool WaitObfSet()
        {
            Stopwatch sw = Stopwatch.StartNew();
            int polls = 0;
            while (true)
            {
                byte st;
                if (!_driver.ReadPortByte(_cmdPort, out st)) return false;
                if ((st & EC_STAT_OBF) != 0) return true;
                if (sw.ElapsedMilliseconds >= EC_TIMEOUT_MS) return false;
                polls++;
                if (polls <= 25) Thread.SpinWait(400);
                else Thread.Sleep(2);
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

        private bool ReadEcByteInternal(byte offset, out byte value)
        {
            value = 0;
            if (!AcquireEcMutex()) return false;
            try
            {
                if (!SendCommandAndOffset(EC_CMD_READ, offset)) return false;
                if (!WaitObfSet())
                {
                    DrainOutputBuffer();
                    return false;
                }
                return _driver.ReadPortByte(_dataPort, out value);
            }
            finally
            {
                ReleaseEcMutex();
            }
        }

        private bool WriteEcByteInternal(byte offset, byte data)
        {
            if (!AcquireEcMutex()) return false;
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

        /// <summary>
        /// Confirmed fan write modeled on TPFanCtrl2 FANCONTROL::SetFan:
        /// writes 0x2F, waits 100 ms for EC latch, reads back 0x2F to confirm (up to 5 tries).
        /// </summary>
        private bool SetFanByteConfirmed(byte targetByte)
        {
            if (!_driver.IsOpen) return false;

            for (int attempt = 0; attempt < 5; attempt++)
            {
                bool writeOk = WriteEcByteInternal(REG_FAN_CONTROL, targetByte);
                Thread.Sleep(100);

                byte readBack;
                bool readOk = ReadEcByteInternal(REG_FAN_CONTROL, out readBack);
                Thread.Sleep(50);

                if (readOk)
                {
                    _lastKnownFanCtrl = readBack;
                }

                if (writeOk && readOk && readBack == targetByte)
                {
                    if (targetByte == 7 && _level7StartMs == 0)
                    {
                        _level7StartMs = Environment.TickCount;
                    }
                    else if (targetByte != 7)
                    {
                        _level7StartMs = 0;
                    }
                    return true;
                }

                if (!_driver.IsOpen) return false;
                if (attempt < 4) Thread.Sleep(200);
            }

            LastError = string.Format("El EC no confirmo escritura 0x{0:X2} en 0x2F.", targetByte);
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

        /// <summary>
        /// Ensures the EC holds the desired level without needlessly rewriting 0x2F
        /// when it is already latched at that exact byte (prevents resetting EC PWM ramp).
        /// For MAX (64 / 0x40), kicks from stopped state with a brief 900ms Level 7 kick first.
        /// </summary>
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

                // If jumping straight from stopped fan (0 RPM) to Disengaged (0x40), give a 900ms regulated kick at 7 first
                if (targetByte == FAN_DISENGAGED && _lastKnownRpm < 800 && currentEcFanByte == 0)
                {
                    SetFanByteConfirmed(7);
                    Thread.Sleep(900);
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
                    Thread.Sleep(900);
                }
                return SetFanByteConfirmed(targetByte);
            }
        }

        public EcSnapshot ReadSnapshot()
        {
            EcSnapshot snap = new EcSnapshot();
            lock (_syncLock)
            {
                if (!_driver.IsOpen || !PawnIODriver.IsDriverRunning())
                {
                    _driver.CloseHandle();
                    snap.DriverLost = true;
                    LastError = _driver.LastError ?? "El driver PawnIO no esta en ejecucion.";
                    return snap;
                }

                snap.EcRevision = _ecRevision;

                byte fanCtrl;
                if (!ReadEcByteInternal(REG_FAN_CONTROL, out fanCtrl))
                {
                    if (!_driver.IsOpen) snap.DriverLost = true;
                    LastError = _driver.LastError ?? "Fallo lectura de registro 0x2F.";
                    return snap;
                }
                snap.FanControlByte = fanCtrl;

                byte lo, hi;
                if (ReadEcByteInternal(REG_FAN_RPM_LO, out lo) && ReadEcByteInternal(REG_FAN_RPM_HI, out hi))
                {
                    int rpm = (hi << 8) | lo;
                    if (rpm >= 0 && rpm <= 12000)
                    {
                        snap.FanRpm = rpm;
                        _lastKnownRpm = rpm;
                    }
                }

                // On EC functional revision >= 3 (ThinkPad L490 and modern ThinkPads),
                // 0xC0-0xC3 are NOT temperatures (0xC2 is Power Supply ID!). Skip them!
                int sensorLimit = (_ecRevision >= 3) ? 8 : 12;
                int maxT = 0;
                string maxName = "";

                for (int i = 0; i < sensorLimit; i++)
                {
                    byte addr = (i < 8) ? (byte)(REG_TEMP0 + i) : (byte)(REG_TEMP1 + (i - 8));
                    byte raw;
                    if (!ReadEcByteInternal(addr, out raw)) continue;

                    // 0x00, 0x80 (-128), and >= 128 are inactive sensors
                    if (raw == 0x00 || raw == 0x80 || raw >= 120 || raw <= 5) continue;

                    int temp = raw;

                    // Erratic sensor guard (quarantine registers flapping >= 20 C repeatedly)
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

                snap.MaxTempC = maxT;
                snap.MaxSensorName = maxName;
                snap.Valid = true;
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
