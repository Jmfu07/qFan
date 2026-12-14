using System;
using System.Runtime.InteropServices;

namespace ThinkFanControl
{
    public sealed class PowerSnapshot
    {
        public bool QuerySucceeded { get; set; }
        public bool HasBattery { get; set; }
        public bool OnAcPower { get; set; }
        public int BatteryPercent { get; set; } // 0..100, or -1 if unknown
        public bool IsCriticalFlag { get; set; }

        public string FormatSummary()
        {
            if (!QuerySucceeded) return "Energia: Desconocida";
            if (!HasBattery) return "Energia: AC (Sin bateria)";
            string ac = OnAcPower ? "AC Conectado" : "En Bateria";
            string pct = (BatteryPercent >= 0) ? (BatteryPercent + "%") : "?%";
            return string.Format("{0} ({1})", ac, pct);
        }
    }

    /// <summary>
    /// Lightweight native Win32 power & battery monitor (GetSystemPowerStatus).
    /// Zero WMI overhead; safe to poll every second and on WM_POWERBROADCAST.
    /// </summary>
    public static class PowerMonitor
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;        // 0 = Offline, 1 = Online, 255 = Unknown
            public byte BatteryFlag;         // 1=High, 2=Low, 4=Critical, 8=Charging, 128=No system battery, 255=Unknown
            public byte BatteryLifePercent;  // 0..100, 255 = Unknown
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS sps);

        public static PowerSnapshot ReadStatus()
        {
            PowerSnapshot snap = new PowerSnapshot();
            SYSTEM_POWER_STATUS sps;
            if (!GetSystemPowerStatus(out sps))
            {
                snap.QuerySucceeded = false;
                snap.OnAcPower = true;
                snap.BatteryPercent = -1;
                return snap;
            }

            snap.QuerySucceeded = true;
            snap.HasBattery = (sps.BatteryFlag != 255) && ((sps.BatteryFlag & 128) == 0);
            snap.OnAcPower = (sps.ACLineStatus == 1);
            snap.BatteryPercent = (sps.BatteryLifePercent <= 100) ? (int)sps.BatteryLifePercent : -1;
            snap.IsCriticalFlag = (sps.BatteryFlag != 255) && ((sps.BatteryFlag & 4) != 0);
            return snap;
        }

        /// <summary>
        /// Evaluates whether low-battery lockout must be active:
        /// - Triggers when running on battery (no AC) and charge <= thresholdPercent (or Critical flag).
        /// - Remains locked until AC charger is connected OR battery charges >= recoveryPercent.
        /// </summary>
        public static bool EvaluateBatteryLockout(
            PowerSnapshot snap,
            bool currentlyLocked,
            int thresholdPercent,
            int recoveryPercent)
        {
            if (snap == null || !snap.QuerySucceeded) return currentlyLocked;
            if (!snap.HasBattery) return false;
            if (snap.OnAcPower) return false;

            // Running on battery (AC offline)
            if (snap.IsCriticalFlag) return true;
            if (snap.BatteryPercent < 0)
            {
                // Unknown percentage while on battery: stay cautious if already locked
                return currentlyLocked;
            }

            if (!currentlyLocked)
            {
                return snap.BatteryPercent <= thresholdPercent;
            }

            // Already locked out: require charging up to recoveryPercent (or AC plug-in handled above)
            int unlockAt = Math.Max(thresholdPercent + 1, recoveryPercent);
            return snap.BatteryPercent < unlockAt;
        }
    }
}
