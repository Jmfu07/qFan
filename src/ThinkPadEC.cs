using System;
using System.Collections.Generic;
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
    /// Automatically uses LpcThinkpadEC (0x1600/0x1604) when supported,
    /// falling back to standard LpcACPIEC (0x62/0x66).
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
                string tpMod = Path.Combine(modulesDir, "LpcThinkpadEC.bin");
                string acpiMod = Path.Combine(modulesDir, "LpcACPIEC.bin");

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

                // 1. Try ThinkPad dedicated secondary EC window (0x1600/0x1604) first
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
                    _driver.CloseHandle();
                }

                // 2. Fallback to standard ACPI EC (0x62/0x66)
                if (_driver.OpenAndLoadModule(acpiMod))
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
                    LastError = "No se pudo leer el EC de ThinkPad en puertos 0x62/0x66.";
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
                return _ecMutex.WaitOne(200);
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

        private bool WaitIbfClear()
        {
            for (int i = 0; i < 400; i++)
            {
                byte st;
                if (!_driver.ReadPortByte(_cmdPort, out st)) return false;
                if ((st & EC_STAT_IBF) == 0) return true;
                Thread.SpinWait(50);
            }
            return false;
        }

        private bool WaitObfSet()
        {
            for (int i = 0; i < 400; i++)
            {
                byte st;
                if (!_driver.ReadPortByte(_cmdPort, out st)) return false;
                if ((st & EC_STAT_OBF) != 0) return true;
                Thread.SpinWait(50);
            }
            return false;
        }

        public bool ReadEcByte(byte reg, out byte value)
        {
            value = 0;
            if (!AcquireEcMutex()) return false;
            try
            {
                if (!WaitIbfClear()) return false;
                if (!_driver.WritePortByte(_cmdPort, EC_CMD_READ)) return false;
                if (!WaitIbfClear()) return false;
                if (!_driver.WritePortByte(_dataPort, reg)) return false;
                if (!WaitObfSet()) return false;
                return _driver.ReadPortByte(_dataPort, out value);
            }
            finally
            {
                ReleaseEcMutex();
            }
        }

        public bool WriteEcByte(byte reg, byte value)
        {
            if (!AcquireEcMutex()) return false;
            try
            {
                if (!WaitIbfClear()) return false;
                if (!_driver.WritePortByte(_cmdPort, EC_CMD_WRITE)) return false;
                if (!WaitIbfClear()) return false;
                if (!_driver.WritePortByte(_dataPort, reg)) return false;
                if (!WaitIbfClear()) return false;
                if (!_driver.WritePortByte(_dataPort, value)) return false;
                return WaitIbfClear();
            }
            finally
            {
                ReleaseEcMutex();
            }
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
                    snap.FanRpm = (hi << 8) | lo;
                }

                int maxT = 0;
                foreach (KeyValuePair<string, byte> kv in SensorMap)
                {
                    byte raw;
                    if (ReadEcByte(kv.Value, out raw))
                    {
                        // 0x00, 0x80 (-128), and 0xFF mean inactive sensor on ThinkPad EC
                        if (raw > 5 && raw < 125)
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

                return WriteEcByte(REG_FAN_CONTROL, val);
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
