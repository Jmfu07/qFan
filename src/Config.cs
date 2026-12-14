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
        Anticheat = 3
    }

    public sealed class FanCurveStep
    {
        public int TempC { get; set; }
        public int Level { get; set; }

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
        public int EmergencyBiosTempC { get; set; }
        public List<FanCurveStep> SmartCurve { get; set; }

        public AppConfig()
        {
            DefaultMode = FanControlMode.Smart;
            ManualLevel = 3;
            HysteresisC = 3;
            PollIntervalMs = 2000;
            EmergencyBiosTempC = 92;
            SmartCurve = new List<FanCurveStep>
            {
                new FanCurveStep(45, 0),
                new FanCurveStep(55, 1),
                new FanCurveStep(62, 2),
                new FanCurveStep(68, 3),
                new FanCurveStep(74, 5),
                new FanCurveStep(80, 7),
                new FanCurveStep(88, 64)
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
                        if (int.TryParse(v, out n)) cfg.ManualLevel = n;
                    }
                    else if (k.Equals("HysteresisC", StringComparison.OrdinalIgnoreCase))
                    {
                        int n;
                        if (int.TryParse(v, out n) && n >= 0 && n <= 15) cfg.HysteresisC = n;
                    }
                    else if (k.Equals("PollIntervalMs", StringComparison.OrdinalIgnoreCase))
                    {
                        int n;
                        if (int.TryParse(v, out n) && n >= 500 && n <= 10000) cfg.PollIntervalMs = n;
                    }
                    else if (k.Equals("EmergencyBiosTempC", StringComparison.OrdinalIgnoreCase))
                    {
                        int n;
                        if (int.TryParse(v, out n) && n >= 75 && n <= 100) cfg.EmergencyBiosTempC = n;
                    }
                    else if (k.Equals("Level", StringComparison.OrdinalIgnoreCase))
                    {
                        string[] parts = v.Split(new char[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        int t, l;
                        if (parts.Length >= 2 && int.TryParse(parts[0], out t) && int.TryParse(parts[1], out l))
                        {
                            loadedCurve.Add(new FanCurveStep(t, l));
                        }
                    }
                }

                if (loadedCurve.Count > 0)
                {
                    loadedCurve.Sort(delegate(FanCurveStep a, FanCurveStep b) { return a.TempC.CompareTo(b.TempC); });
                    cfg.SmartCurve = loadedCurve;
                }
            }
            catch { }

            return cfg;
        }

        public void Save()
        {
            try
            {
                List<string> lines = new List<string>();
                lines.Add("# qFan - Configuracion");
                lines.Add("DefaultMode=" + DefaultMode.ToString());
                lines.Add("ManualLevel=" + ManualLevel);
                lines.Add("HysteresisC=" + HysteresisC);
                lines.Add("PollIntervalMs=" + PollIntervalMs);
                lines.Add("EmergencyBiosTempC=" + EmergencyBiosTempC);
                lines.Add("# Curva Smart: Level=TempC,Nivel (0-7 o 64=Max)");
                foreach (FanCurveStep s in SmartCurve)
                {
                    lines.Add("Level=" + s.TempC + "," + s.Level);
                }
                File.WriteAllLines(ConfigPath, lines.ToArray());
            }
            catch { }
        }

        /// <summary>
        /// Evaluates target fan level with hysteresis so the fan doesn't oscillate.
        /// </summary>
        public int EvaluateSmartLevel(int currentTempC, int previousLevel)
        {
            if (SmartCurve == null || SmartCurve.Count == 0) return 3;

            int desiredUp = 0;
            foreach (FanCurveStep step in SmartCurve)
            {
                if (currentTempC >= step.TempC) desiredUp = step.Level;
            }

            if (desiredUp >= previousLevel) return desiredUp;

            // Stepping down requires temp to drop below threshold - HysteresisC
            int desiredDown = 0;
            foreach (FanCurveStep step in SmartCurve)
            {
                if (currentTempC >= (step.TempC - HysteresisC)) desiredDown = step.Level;
            }
            return Math.Min(previousLevel, desiredDown);
        }
    }
}
