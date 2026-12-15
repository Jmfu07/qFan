using System;
using System.Collections.Generic;
using System.IO;

namespace ThinkFanControl
{
    public enum FanControlMode
    {
        Bios = 0,
        Smart = 1,
        Manual = 2,
        Anticheat = 3,
        Turbo = 4
    }

    public sealed class FanCurveStep
    {
        public int TempC { get; set; }
        public int Level { get; set; } // 0..7 or 64 (Disengaged Turbo)

        public FanCurveStep(int tempC, int level)
        {
            TempC = tempC;
            Level = level;
        }
    }

    public sealed class AppConfig
    {
        public FanControlMode DefaultMode { get; set; }
        public int ManualLevel { get; set; }
        public int HysteresisC { get; set; }
        public int PollIntervalMs { get; set; }
        public int ManualSafeTempC { get; set; }
        public int EmergencyBiosTempC { get; set; }
        public int LowBatteryThresholdPercent { get; set; }
        public int LowBatteryRecoveryPercent { get; set; }
        public int MaxConsecutiveEcErrors { get; set; }
        public bool PauseLenovoThermalService { get; set; }
        public bool BiosOnDisplayOff { get; set; }
        public List<FanCurveStep> SmartCurve { get; set; }

        public AppConfig()
        {
            DefaultMode = FanControlMode.Smart;
            ManualLevel = 4;
            HysteresisC = 4;
            PollIntervalMs = 2000;
            ManualSafeTempC = 85;
            EmergencyBiosTempC = 90;
            LowBatteryThresholdPercent = 20;
            LowBatteryRecoveryPercent = 25;
            MaxConsecutiveEcErrors = 5;
            PauseLenovoThermalService = true;
            BiosOnDisplayOff = true;
            SmartCurve = CreateBalancedL490Preset();
        }

        public static List<FanCurveStep> CreateSilentPreset()
        {
            return new List<FanCurveStep>
            {
                new FanCurveStep(48, 0),
                new FanCurveStep(58, 1),
                new FanCurveStep(66, 2),
                new FanCurveStep(74, 4),
                new FanCurveStep(82, 7),
                new FanCurveStep(88, 64)
            };
        }

        public static List<FanCurveStep> CreateBalancedL490Preset()
        {
            return new List<FanCurveStep>
            {
                new FanCurveStep(45, 0),
                new FanCurveStep(54, 1),
                new FanCurveStep(61, 2),
                new FanCurveStep(67, 4),
                new FanCurveStep(73, 6),
                new FanCurveStep(79, 7),
                new FanCurveStep(85, 64)
            };
        }

        public static List<FanCurveStep> CreateGamingTurboPreset()
        {
            return new List<FanCurveStep>
            {
                new FanCurveStep(40, 1),
                new FanCurveStep(50, 3),
                new FanCurveStep(58, 5),
                new FanCurveStep(65, 7),
                new FanCurveStep(75, 64)
            };
        }

        private static string ConfigPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "qFan.ini"); }
        }

        public static AppConfig Load()
        {
            AppConfig cfg = new AppConfig();
            if (!File.Exists(ConfigPath)) return cfg;

            try
            {
                List<FanCurveStep> loadedCurve = new List<FanCurveStep>();
                string[] lines = File.ReadAllLines(ConfigPath);
                foreach (string rawLine in lines)
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;

                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();

                    if (k.Equals("DefaultMode", StringComparison.OrdinalIgnoreCase))
                    {
                        FanControlMode m;
                        if (Enum.TryParse(v, true, out m)) cfg.DefaultMode = m;
                    }
                    else if (k.Equals("ManualLevel", StringComparison.OrdinalIgnoreCase))
                    {
                        int n;
                        if (int.TryParse(v, out n)) cfg.ManualLevel = NormalizeLevel(n);
                    }
                    else if (k.Equals("HysteresisC", StringComparison.OrdinalIgnoreCase))
                    {
                        int n;
                        if (int.TryParse(v, out n) && n >= 1 && n <= 12) cfg.HysteresisC = n;
                    }
                    else if (k.Equals("PollIntervalMs", StringComparison.OrdinalIgnoreCase))
                    {
                        int n;
                        if (int.TryParse(v, out n) && n >= 1200 && n <= 10000) cfg.PollIntervalMs = n;
                    }
                    else if (k.Equals("ManualSafeTempC", StringComparison.OrdinalIgnoreCase))
                    {
                        int n;
                        if (int.TryParse(v, out n) && n >= 70 && n <= 92) cfg.ManualSafeTempC = n;
                    }
                    else if (k.Equals("EmergencyBiosTempC", StringComparison.OrdinalIgnoreCase))
                    {
                        int n;
                        if (int.TryParse(v, out n) && n >= 80 && n <= 98) cfg.EmergencyBiosTempC = n;
                    }
                    else if (k.Equals("LowBatteryThresholdPercent", StringComparison.OrdinalIgnoreCase))
                    {
                        int n;
                        if (int.TryParse(v, out n) && n >= 5 && n <= 50) cfg.LowBatteryThresholdPercent = n;
                    }
                    else if (k.Equals("LowBatteryRecoveryPercent", StringComparison.OrdinalIgnoreCase))
                    {
                        int n;
                        if (int.TryParse(v, out n) && n >= 10 && n <= 60) cfg.LowBatteryRecoveryPercent = n;
                    }
                    else if (k.Equals("MaxConsecutiveEcErrors", StringComparison.OrdinalIgnoreCase))
                    {
                        int n;
                        if (int.TryParse(v, out n) && n >= 2 && n <= 10) cfg.MaxConsecutiveEcErrors = n;
                    }
                    else if (k.Equals("PauseLenovoThermalService", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(v, out b)) cfg.PauseLenovoThermalService = b;
                    }
                    else if (k.Equals("BiosOnDisplayOff", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(v, out b)) cfg.BiosOnDisplayOff = b;
                    }
                    else if (k.Equals("Level", StringComparison.OrdinalIgnoreCase))
                    {
                        string[] parts = v.Split(new char[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        int t, l;
                        if (parts.Length >= 2 && int.TryParse(parts[0], out t) && int.TryParse(parts[1], out l))
                        {
                            t = Math.Max(30, Math.Min(98, t));
                            loadedCurve.Add(new FanCurveStep(t, NormalizeLevel(l)));
                        }
                    }
                }

                if (cfg.LowBatteryRecoveryPercent <= cfg.LowBatteryThresholdPercent)
                {
                    cfg.LowBatteryRecoveryPercent = Math.Min(60, cfg.LowBatteryThresholdPercent + 5);
                }
                if (cfg.EmergencyBiosTempC <= cfg.ManualSafeTempC)
                {
                    cfg.ManualSafeTempC = Math.Max(70, cfg.EmergencyBiosTempC - 5);
                }

                if (loadedCurve.Count >= 2)
                {
                    loadedCurve.Sort(delegate(FanCurveStep a, FanCurveStep b) { return a.TempC.CompareTo(b.TempC); });
                    cfg.SmartCurve = loadedCurve;
                }
            }
            catch { }

            return cfg;
        }

        public static int NormalizeLevel(int lvl)
        {
            if (lvl >= 64) return 64;
            if (lvl < 0) return 0;
            if (lvl > 7) return 7;
            return lvl;
        }

        public static int LevelToOrder(int lvl)
        {
            return (lvl >= 64) ? 8 : Math.Max(0, Math.Min(7, lvl));
        }

        public static int OrderToLevel(int order)
        {
            if (order >= 8) return 64;
            if (order < 0) return 0;
            return order;
        }

        public void Save()
        {
            try
            {
                List<string> lines = new List<string>();
                lines.Add("# qFan - Configuracion y Fail-Safes");
                lines.Add("DefaultMode=" + DefaultMode.ToString());
                lines.Add("ManualLevel=" + ManualLevel);
                lines.Add("HysteresisC=" + HysteresisC);
                lines.Add("PollIntervalMs=" + PollIntervalMs);
                lines.Add("ManualSafeTempC=" + ManualSafeTempC);
                lines.Add("EmergencyBiosTempC=" + EmergencyBiosTempC);
                lines.Add("LowBatteryThresholdPercent=" + LowBatteryThresholdPercent);
                lines.Add("LowBatteryRecoveryPercent=" + LowBatteryRecoveryPercent);
                lines.Add("MaxConsecutiveEcErrors=" + MaxConsecutiveEcErrors);
                lines.Add("PauseLenovoThermalService=" + PauseLenovoThermalService);
                lines.Add("BiosOnDisplayOff=" + BiosOnDisplayOff);
                lines.Add("# Curva Smart: Level=TempC,Nivel (0-7 o 64=Turbo/Max)");
                foreach (FanCurveStep s in SmartCurve)
                {
                    lines.Add("Level=" + s.TempC + "," + s.Level);
                }
                File.WriteAllLines(ConfigPath, lines.ToArray());
            }
            catch { }
        }

        public int EvaluateSmartLevel(int currentTempC, int previousLevel)
        {
            if (SmartCurve == null || SmartCurve.Count == 0) return 3;

            int prevOrder = LevelToOrder(previousLevel);

            int upOrder = LevelToOrder(SmartCurve[0].Level);
            if (currentTempC < SmartCurve[0].TempC)
            {
                upOrder = 0;
            }
            foreach (FanCurveStep step in SmartCurve)
            {
                if (currentTempC >= step.TempC)
                {
                    int stepOrd = LevelToOrder(step.Level);
                    if (stepOrd > upOrder) upOrder = stepOrd;
                }
            }

            if (upOrder >= prevOrder)
            {
                return OrderToLevel(upOrder);
            }

            int downOrder = 0;
            foreach (FanCurveStep step in SmartCurve)
            {
                if (currentTempC > (step.TempC - HysteresisC))
                {
                    int stepOrd = LevelToOrder(step.Level);
                    if (stepOrd > downOrder) downOrder = stepOrd;
                }
            }

            return OrderToLevel(Math.Min(prevOrder, downOrder));
        }
    }
}
