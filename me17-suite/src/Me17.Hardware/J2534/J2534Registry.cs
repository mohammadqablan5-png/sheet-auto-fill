using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Me17.Hardware.J2534;

public sealed record J2534DeviceInfo(string Name, string Vendor, string FunctionLibrary, bool SupportsCan, bool IsScanmatik, string RegistryKey);

/// <summary>Enumerates installed PassThru drivers (HKLM\SOFTWARE\PassThruSupport.04.04, 32- and 64-bit views).</summary>
public static class J2534Registry
{
    public static List<J2534DeviceInfo> Enumerate()
    {
        var list = new List<J2534DeviceInfo>();
        if (!OperatingSystem.IsWindows()) return list;
        Scan(list, RegistryView.Registry32);
        Scan(list, RegistryView.Registry64);
        return list.GroupBy(d => d.FunctionLibrary.ToLowerInvariant()).Select(g => g.First()).ToList();
    }

    [SupportedOSPlatform("windows")]
    private static void Scan(List<J2534DeviceInfo> list, RegistryView view)
    {
        try
        {
            using var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var root = hk.OpenSubKey(@"SOFTWARE\PassThruSupport.04.04");
            if (root == null) return;
            foreach (var sub in root.GetSubKeyNames())
            {
                using var k = root.OpenSubKey(sub);
                if (k == null) continue;
                var name = k.GetValue("Name") as string ?? sub;
                var vendor = k.GetValue("Vendor") as string ?? "";
                var lib = k.GetValue("FunctionLibrary") as string ?? "";
                bool can = k.GetValue("CAN") is int c && c != 0;
                if (lib.Length == 0) continue;
                bool sm = IsScanmatik(name + " " + vendor + " " + lib);
                list.Add(new J2534DeviceInfo(name, vendor, lib, can, sm, $@"{root.Name}\{sub}"));
            }
        }
        catch { }
    }

    public static bool IsScanmatik(string s) =>
        s.Contains("scanmatik", StringComparison.OrdinalIgnoreCase) || System.Text.RegularExpressions.Regex.IsMatch(s, @"\bSM[\s\-]?[23]\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
}
