using Me17.Core.Engine;

namespace Me17.Core.Protocols.Obd2;

/// <summary>SAE J1979 / ISO 15031-5 helpers (mode 09 vehicle information).</summary>
public static class Obd2
{
    public const byte ModeVehicleInfo = 0x09;
    public const byte PidVin = 0x02;
    public const byte PidCalId = 0x04;
    public const byte PidCvn = 0x06;

    public static bool IsObdRequest(byte[] p) => p.Length >= 1 && p[0] is >= 0x01 and <= 0x0A;
    public static bool IsObdResponse(byte[] p) => p.Length >= 1 && p[0] is >= 0x41 and <= 0x4A;

    public static string ModeName(byte mode) => mode switch
    {
        0x01 => "OBD Mode 01 Current Data", 0x02 => "OBD Mode 02 Freeze Frame", 0x03 => "OBD Mode 03 Stored DTCs",
        0x04 => "OBD Mode 04 Clear DTCs", 0x05 => "OBD Mode 05 O2 Monitoring", 0x06 => "OBD Mode 06 On-board Monitoring",
        0x07 => "OBD Mode 07 Pending DTCs", 0x08 => "OBD Mode 08 Control", 0x09 => "OBD Mode 09 Vehicle Info",
        0x0A => "OBD Mode 0A Permanent DTCs", _ => $"OBD Mode {mode:X2}",
    };

    /// <summary>
    /// Parses 49 06 [count] CVN(4 bytes)*count. On CAN the count byte is present; some ECUs omit it,
    /// so both forms are accepted.
    /// </summary>
    public static List<string> ParseCvn(byte[] rsp)
    {
        if (rsp.Length < 2 || rsp[0] != 0x49 || rsp[1] != PidCvn) throw new FormatException("Not a 49 06 response");
        var body = rsp.AsSpan(2);
        var result = new List<string>();
        if (body.Length % 4 == 1 && body[0] * 4 == body.Length - 1) body = body[1..];
        for (int i = 0; i + 3 < body.Length; i += 4) result.Add(Hex.Format(body.Slice(i, 4), ""));
        return result;
    }

    /// <summary>Parses 49 02 [count] VIN(17).</summary>
    public static string? ParseVin(byte[] rsp)
    {
        if (rsp.Length < 2 || rsp[0] != 0x49 || rsp[1] != PidVin) return null;
        var body = rsp.AsSpan(2);
        if (body.Length == 18) body = body[1..];
        return Hex.AsciiOrNull(body);
    }

    /// <summary>ISO 15031-6 two-byte DTC to P/C/B/U text (e.g. 0x0301 → P0301).</summary>
    public static string DtcToText(ushort code)
    {
        char sys = "PCBU"[(code >> 14) & 3];
        return $"{sys}{(code >> 12) & 3}{(code >> 8) & 0xF:X}{(code >> 4) & 0xF:X}{code & 0xF:X}";
    }
}
