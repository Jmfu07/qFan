using System;
using Microsoft.Win32;

namespace ThinkFanControl
{
    public enum HardwareVendor
    {
        Unknown = 0,
        LenovoThinkPad = 1,
        LenovoOther = 2,
        HpNotebook = 3,
        OtherVendor = 4
    }

    /// <summary>
    /// SMBIOS hardware detector & BIOS register-map safety gate.
    /// Guarantees ThinkPad EC register 0x2F is ONLY writable on confirmed Lenovo ThinkPads,
    /// while preparing clean profile routing for HP (EliteBook/ProBook/OMEN/Pavilion) and other brands.
    /// </summary>
    public sealed class HardwareProfile
    {
        public HardwareVendor Vendor { get; private set; }
        public string Manufacturer { get; private set; }
        public string Family { get; private set; }
        public string ProductName { get; private set; }
        public string DisplayModel { get; private set; }
        public string ProfileSummary { get; private set; }
        public bool AllowThinkPadEcWrite { get; private set; }
        public bool AllowAcpiEcRead { get; private set; }

        private HardwareProfile() { }

        public static HardwareProfile Detect()
        {
            HardwareProfile p = new HardwareProfile();
            p.Manufacturer = ReadBiosString("SystemManufacturer");
            p.Family = ReadBiosString("SystemFamily");
            p.ProductName = ReadBiosString("SystemProductName");
            string sysVer = ReadBiosString("SystemVersion");

            string mfgUpper = p.Manufacturer.ToUpperInvariant();
            string famUpper = p.Family.ToUpperInvariant();
            string verUpper = sysVer.ToUpperInvariant();
            string prodUpper = p.ProductName.ToUpperInvariant();

            if (mfgUpper.Contains("LENOVO"))
            {
                bool isThinkPad =
                    famUpper.Contains("THINKPAD") ||
                    verUpper.Contains("THINKPAD") ||
                    prodUpper.Contains("THINKPAD");

                if (isThinkPad)
                {
                    p.Vendor = HardwareVendor.LenovoThinkPad;
                    string modelLabel = !string.IsNullOrEmpty(p.Family) && p.Family.IndexOf("ThinkPad", StringComparison.OrdinalIgnoreCase) >= 0
                        ? p.Family
                        : (!string.IsNullOrEmpty(sysVer) ? sysVer : p.ProductName);
                    p.DisplayModel = modelLabel.Trim();
                    p.AllowThinkPadEcWrite = true;
                    p.AllowAcpiEcRead = true;
                    p.ProfileSummary = "Perfil ThinkPad EC (0x2F R/W verificado)";
                }
                else
                {
                    p.Vendor = HardwareVendor.LenovoOther;
                    p.DisplayModel = ("Lenovo " + (!string.IsNullOrEmpty(p.Family) ? p.Family : p.ProductName)).Trim();
                    p.AllowThinkPadEcWrite = false;
                    p.AllowAcpiEcRead = false;
                    p.ProfileSummary = "Lenovo IdeaPad/Legion (Escritura 0x2F bloqueada por seguridad)";
                }
            }
            else if (mfgUpper == "HP" || mfgUpper.Contains("HEWLETT") || mfgUpper.Contains("PACKARD"))
            {
                p.Vendor = HardwareVendor.HpNotebook;
                string hpLabel = !string.IsNullOrEmpty(p.ProductName) ? p.ProductName : p.Family;
                p.DisplayModel = string.IsNullOrEmpty(hpLabel) ? "HP Notebook" : hpLabel.Trim();
                // Safety rule: NEVER write ThinkPad register 0x2F on an HP EC!
                // HP laptops use per-series EC offsets (e.g. HP ProBook/EliteBook/OMEN); keep read-only safe mode until matched.
                p.AllowThinkPadEcWrite = false;
                p.AllowAcpiEcRead = false;
                p.ProfileSummary = "Perfil HP detectado (Proteccion BIOS activa: modo solo monitoreo)";
            }
            else
            {
                p.Vendor = HardwareVendor.OtherVendor;
                string generic = (p.Manufacturer + " " + p.ProductName).Trim();
                p.DisplayModel = string.IsNullOrEmpty(generic) ? "PC Generico" : generic;
                p.AllowThinkPadEcWrite = false;
                p.AllowAcpiEcRead = false;
                p.ProfileSummary = "Equipo no-ThinkPad (Proteccion BIOS: escritura EC bloqueada)";
            }

            return p;
        }

        private static string ReadBiosString(string valueName)
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS"))
                {
                    if (key == null) return "";
                    object val = key.GetValue(valueName);
                    return val != null ? val.ToString().Trim() : "";
                }
            }
            catch
            {
                return "";
            }
        }
    }
}
