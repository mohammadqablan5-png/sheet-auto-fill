using System.Globalization;
using System.Text;

namespace Me17.Core.Engine;

public static class Hex
{
    /// <summary>
    /// Like <see cref="Format"/>, but KWP2000/UDS security-access seeds and keys (SID 0x27 / 0x67) are replaced by their
    /// length. Seeds and keys are never written to traces, reports or evidence.
    /// </summary>
    public static string FormatRedacted(ReadOnlySpan<byte> msg) =>
        msg.Length > 2 && (msg[0] == 0x27 || msg[0] == 0x67)
            ? $"{msg[0]:X2} {msg[1]:X2} <{msg.Length - 2} security bytes hidden>"
            : Format(msg);

    /// <summary>CCP: UNLOCK CRO key bytes and GET_SEED DTO seed bytes are replaced by a marker.</summary>
    public static string FormatCcpRedacted(byte cmd, ReadOnlySpan<byte> frame, bool isDto) =>
        !isDto && cmd == 0x13 && frame.Length > 2 ? $"{frame[0]:X2} {frame[1]:X2} <key hidden>"
        : isDto && cmd == 0x12 && frame.Length > 4 ? $"{Format(frame[..4])} <seed hidden>"
        : Format(frame);

    public static string Format(ReadOnlySpan<byte> data, string sep = " ")
    {
        if (data.Length == 0) return "";
        var sb = new StringBuilder(data.Length * (2 + sep.Length));
        for (int i = 0; i < data.Length; i++)
        {
            if (i > 0) sb.Append(sep);
            sb.Append(data[i].ToString("X2"));
        }
        return sb.ToString();
    }

    public static byte[] Parse(string text)
    {
        var clean = new StringBuilder();
        foreach (var tok in text.Split(new[] { ' ', ',', '-', ':', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var t = tok.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? tok[2..] : tok;
            if (t.Length % 2 == 1) t = "0" + t;
            clean.Append(t);
        }
        var s = clean.ToString();
        var result = new byte[s.Length / 2];
        for (int i = 0; i < result.Length; i++)
            result[i] = byte.Parse(s.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return result;
    }

    public static bool TryParseByte(string tok, out byte b)
    {
        var t = tok.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? tok[2..] : tok;
        return byte.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b) && t.Length <= 2;
    }

    public static bool TryParseUInt(string tok, out uint v)
    {
        var t = tok.Trim();
        if (t.EndsWith("h", StringComparison.OrdinalIgnoreCase)) t = t[..^1];
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        return uint.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v);
    }

    public static string Ascii(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder(data.Length);
        foreach (var b in data) sb.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
        return sb.ToString();
    }

    /// <summary>Printable ASCII with trailing pad bytes (00, FF, 20) trimmed; null when not mostly printable.</summary>
    public static string? AsciiOrNull(ReadOnlySpan<byte> data)
    {
        int end = data.Length;
        while (end > 0 && (data[end - 1] == 0x00 || data[end - 1] == 0xFF || data[end - 1] == 0x20)) end--;
        if (end == 0) return null;
        int printable = 0;
        for (int i = 0; i < end; i++) if (data[i] is >= 0x20 and < 0x7F) printable++;
        return printable == end ? Encoding.ASCII.GetString(data[..end]) : null;
    }
}
