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
        public int MaxTempC { get; set; }
        public int CpuTempC { get; set; }
        public int FanRpm { get; set; }
        public byte FanControlByte { get; set; }
        public Dictionary<string, int> Sensors { get; set; }

        public EcSnapshot()
        {
            Sensors = new Dictionary<string, int>();
        }
    }

    /// <summary>
    /// ThinkPad Embedded Controller interface over PawnIO.
    /// Uses LpcACPIEC (0x62/0x66 - same ports as TVicPort) first for maximum
    /// stability on L490/T-series, with fallback to LpcThinkpadEC (0x1600/0x1604).
    /// </summary>
    public sealed class ThinkPadEC : IDisposable
    {
        // Standard ThinkPad EC registers
        private const byte REG_FAN_CONTROL = 0x2F;
        private const byte REG_FAN_RPM_LO  = 0x84;
        private const byte REG_FAN_RPM_HI  = 0x85;

        // Fan mode values
        public const byte FAN_BIOS_AUTO   = 0x80;
        public const byte FAN_DISENGAGED  = 0x40;

        // ACPI EC commands & status bits
        private const byte EC_CMD_READ  = 0x80;
        private const byte EC_CMD_WRITE = 0x81;
        private const byte EC_STAT_OBF  = 0x01; // Output Buffer Full
        private const byte EC_STAT_IBF  = 0x02; // Input Buffer Full

        private const int EC_TIMEOUT_MS = 100;
        private const int EC_MAX_RETRIES = 3;

        private static readonly KeyValuePair<string, byte>[] SensorMap = new KeyValuePair<string, byte>[]
        {
            new KeyValuePair<string, byte>("CPU",  0x78),
            new KeyValuePair<string, byte>("APS",  0x79),
            new KeyValuePair<string, byte>("PCM",  0x7A),
            new KeyValuePair<string, byte>("GPU",  0x7B),
            new KeyValuePair<string, byte>("BAT1", 0x7C),
            new KeyValuePair<string, byte>("X7D",  0x7D),
            new KeyValuePair<string, byte>("BAT2", 0x7E),
            new KeyValuePair<string, byte>("X7F",  0x7F),
            new KeyValuePair<string, byte>("BUS",  0xC0),
            new KeyValuePair<string, byte>("PCI",  0xC1),
            new KeyValuePair<string, byte>("PWR",  0xC2),
            new KeyValuePair<string, byte>("XC3",  0xC3)
        };

        private readonly PawnIODriver _driver = new PawnIODriver();
        private readonly object _syncLock = new object();
        private Mutex _ecMutex;

        private ushort _dataPort = 0x62;
        private ushort _cmdPort = 0x66;

        public bool IsConnected { get; private set; }
        public string ActiveBackend { get; private set; }
        public string LastError { get; private set; }

        public bool Connect()
        {
            lock (_syncLock)
            {
                Disconnect(false);

                string modulesDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "modules");
                string acpiMod = Path.Combine(modulesDir, "LpcACPIEC.bin");
                string tpMod = Path.Combine(modulesDir, "LpcThinkpadEC.bin");

                // Acquire or create standard ACPI EC global mutex
                try
                {
                    bool created;
                    _ecMutex = new Mutex(false, "Global\\Access_EC", out created);
                }
                catch
                {
                    _ecMutex = null;
                }

                // 1. Primary: standard ACPI EC (0x62/0x66 - exact ports used by TVicPort/TPFanControl)
                if (File.Exists(acpiMod) && _driver.OpenAndLoadModule(acpiMod))
                {
                    _dataPort = 0x62;
                    _cmdPort = 0x66;
                    byte testReg;
                    if (ReadEcByte(REG_FAN_CONTROL, out testReg))
                    {
                        IsConnected = true;
                        ActiveBackend = "PawnIO (LpcACPIEC 0x62/0x66)";
                        LastError = null;
                        return true;
                    }
                    _driver.CloseHandle();
                }

                // 2. Fallback: ThinkPad secondary EC window (0x1600/0x1604)
                if (File.Exists(tpMod) && _driver.OpenAndLoadModule(tpMod))
                {
                    _dataPort = 0x1600;
                    _cmdPort = 0x1604;
                    byte testReg;
                    if (ReadEcByte(REG_FAN_CONTROL, out testReg))
                    {
                        IsConnected = true;
                        ActiveBackend = "PawnIO (LpcThinkpadEC 0x1600)";
                        LastError = null;
                        return true;
                    }
                    LastError = "No se pudo leer el EC de ThinkPad en 0x62/0x66 ni 0x1600/0x1604.";
                    _driver.CloseHandle();
                }
                else
                {
                    LastError = _driver.LastError;
                }

                IsConnected = false;
                ActiveBackend = "Desconectado";
                return false;
            }
        }

        public void Disconnect(bool restoreBiosFirst)
        {
            lock (_syncLock)
            {
                if (IsConnected && restoreBiosFirst)
                {
                    try { SetBiosAuto(); } catch { }
                }

                _driver.CloseHandle();
                IsConnected = false;
                ActiveBackend = "Desconectado (BIOS Auto)";

                if (_ecMutex != null)
                {
                    try { _ecMutex.Dispose(); } catch { }
                    _ecMutex = null;
                }
            }
        }

        private bool AcquireEcMutex()
        {
            if (_ecMutex == null) return true;
            try
            {
                return _ecMutex.WaitOne(500);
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

        private void DrainObf()
        {
            for (int i = 0; i < 8; i++)
            {
                byte st;
                if (!_driver.ReadPortByte(_cmdPort, out st)) break;
                if ((st & EC_STAT_OBF) == 0) break;
                byte dummy;
                _driver.ReadPortByte(_dataPort, out dummy);
            }
        }

        private bool WaitIbfClear()
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < EC_TIMEOUT_MS)
            {
                byte st;
                if (!_driver.ReadPortByte(_cmdPort, out st)) return false;
                if ((st & EC_STAT_IBF) == 0) return true;
                Thread.SpinWait(200);
            }
            return false;
        }

        private bool WaitObfSet()
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < EC_TIMEOUT_MS)
            {
                byte st;
                if (!_driver.ReadPortByte(_cmdPort, out st)) return false;
                if ((st & EC_STAT_OBF) != 0) return true;
                Thread.SpinWait(200);
            }
            return false;
        }

        public bool ReadEcByte(byte reg, out byte value)
        {
            value = 0;
            for (int attempt = 0; attempt < EC_MAX_RETRIES; attempt++)
            {
                if (!AcquireEcMutex())
                {
                    Thread.Sleep(5);
                    continue;
                }
                try
                {
                    DrainObf();
                    if (!WaitIbfClear()) continue;
                    if (!_driver.WritePortByte(_cmdPort, EC_CMD_READ)) continue;
                    if (!WaitIbfClear()) continue;
                    if (!_driver.WritePortByte(_dataPort, reg)) continue;
                    if (!WaitObfSet()) continue;
                    if (_driver.ReadPortByte(_dataPort, out value)) return true;
                }
                finally
                {
                    ReleaseEcMutex();
                }
                Thread.Sleep(5);
            }
            return false;
        }

        public bool WriteEcByte(byte reg, byte value)
        {
            for (int attempt = 0; attempt < EC_MAX_RETRIES; attempt++)
            {
                if (!AcquireEcMutex())
                {
                    Thread.Sleep(5);
                    continue;
                }
                try
                {
                    DrainObf();
                    if (!WaitIbfClear()) continue;
                    if (!_driver.WritePortByte(_cmdPort, EC_CMD_WRITE)) continue;
                    if (!WaitIbfClear()) continue;
                    if (!_driver.WritePortByte(_dataPort, reg)) continue;
                    if (!WaitIbfClear()) continue;
                    if (!_driver.WritePortByte(_dataPort, value)) continue;
                    if (WaitIbfClear()) return true;
                }
                finally
                {
                    ReleaseEcMutex();
                }
                Thread.Sleep(5);
            }
            return false;
        }

        public EcSnapshot ReadSnapshot()
        {
            EcSnapshot snap = new EcSnapshot();
            lock (_syncLock)
            {
                if (!IsConnected) return snap;

                byte fanCtrl;
                if (!ReadEcByte(REG_FAN_CONTROL, out fanCtrl)) return snap;
                snap.FanControlByte = fanCtrl;

                byte lo, hi;
                if (ReadEcByte(REG_FAN_RPM_LO, out lo) && ReadEcByte(REG_FAN_RPM_HI, out hi))
                {
                    int rpm = (hi << 8) | lo;
                    if (rpm >= 0 && rpm <= 12000) snap.FanRpm = rpm;
                }

                int maxT = 0;
                foreach (KeyValuePair<string, byte> kv in SensorMap)
                {
                    byte raw;
                    if (ReadEcByte(kv.Value, out raw))
                    {
                        // 0x00, 0x80 (-128), and 0xFF mean inactive sensor on ThinkPad EC
                        if (raw > 10 && raw < 120)
                        {
                            snap.Sensors[kv.Key] = raw;
                            if (kv.Key == "CPU") snap.CpuTempC = raw;
                            if (raw > maxT) maxT = raw;
                        }
                    }
                }

                snap.MaxTempC = maxT;
                snap.Valid = true;
                return snap;
            }
        }

        public bool SetBiosAuto()
        {
            lock (_syncLock)
            {
                if (!IsConnected) return false;
                return WriteEcByte(REG_FAN_CONTROL, FAN_BIOS_AUTO);
            }
        }

        public bool SetManualLevel(int level)
        {
            lock (_syncLock)
            {
                if (!IsConnected) return false;
                byte val;
                if (level == 64) val = FAN_DISENGAGED;
                else if (level < 0) val = 0;
                else if (level > 7) val = 7;
                else val = (byte)level;

                // Write and verify readback once if needed
                if (!WriteEcByte(REG_FAN_CONTROL, val)) return false;
                byte verify;
                if (ReadEcByte(REG_FAN_CONTROL, out verify) && verify != val)
                {
                    WriteEcByte(REG_FAN_CONTROL, val);
                }
                return true;
            }
        }

        public static string DescribeFanByte(byte b)
        {
            if ((b & 0x80) != 0) return "BIOS Auto";
            if ((b & 0x40) != 0) return "Max (Disengaged)";
            int lvl = b & 0x07;
            if (lvl == 0) return "Nivel 0 (Apagado)";
            return "Nivel " + lvl;
        }

        public void Dispose()
        {
            Disconnect(true);
            _driver.Dispose();
        }
    }
}
