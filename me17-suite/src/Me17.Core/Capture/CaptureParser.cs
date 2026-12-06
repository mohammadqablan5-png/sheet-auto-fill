using System.Globalization;
using System.Text.RegularExpressions;
using Me17.Core.Can;
using Me17.Core.Engine;

namespace Me17.Core.Capture;

public sealed class CaptureFile
{
    public string Path { get; init; } = "";
    public string Format { get; set; } = "unknown";
    public List<CanFrame> Frames { get; } = new();
    /// <summary>Source line number (1-based) of each frame, same index as <see cref="Frames"/>.</summary>
    public List<int> Lines { get; } = new();
    public int TotalLines { get; set; }
    public int CommentLines { get; set; }
    public int HeaderLines { get; set; }
    public int ErrorFrames { get; set; }
    public List<(int line, string text)> UnparsedSamples { get; } = new();
    public int UnparsedCount { get; set; }
    public string TimestampUnit { get; set; } = "ms";
    public string TimestampUnitReason { get; set; } = "";
    public int? HeaderBitrate { get; set; }
    public string? HeaderBitrateText { get; set; }
    public List<string> Warnings { get; } = new();
    public double DurationMs => Frames.Count < 2 ? 0 : Frames[^1].TimestampMs - Frames[0].TimestampMs;
}

/// <summary>
/// Reads PCAN-View .trc (v1.x and v2.x), PCAN CSV exports and generic CSV/TXT CAN logs.
/// Every line is parsed independently; lines that are not frames are counted and sampled, never silently dropped.
/// </summary>
public static class CaptureParser
{
    private static readonly char[] Seps = { ' ', '\t', ',', ';', '|' };
    private static readonly Regex KbitRx = new(@"(\d{2,4})\s*k(?:bit|bps|b/s|baud|Bd)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BitRx = new(@"(?:BITRATE|baud\s*rate|bit\s*rate)\s*[=:]?\s*(\d{4,7})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ClockRx = new(@"^(\d{1,2}):(\d{2}):(\d{2}(?:\.\d+)?)$", RegexOptions.Compiled);

    public static CaptureFile Parse(string path) => Parse(path, File.ReadLines(path));

    public static CaptureFile Parse(string path, IEnumerable<string> lines)
    {
        var cap = new CaptureFile { Path = path };
        var rawTimes = new List<double>();
        string headerText = "";
        int ln = 0;
        foreach (var raw in lines)
        {
            ln++;
            var line = raw.Trim().Trim('﻿');
            if (line.Length == 0) continue;
            if (line.StartsWith(';') || line.StartsWith('#') || line.StartsWith("//"))
            {
                cap.CommentLines++;
                if (headerText.Length < 20000) headerText += line + "\n";
                if (line.StartsWith(";$FILEVERSION", StringComparison.OrdinalIgnoreCase)) cap.Format = "PCAN trc v" + line.Split('=').Last().Trim();
                continue;
            }
            if (TryParseLine(line, out var frame, out var tsRaw, out bool isError))
            {
                if (isError) { cap.ErrorFrames++; continue; }
                cap.Frames.Add(frame!);
                cap.Lines.Add(ln);
                rawTimes.Add(tsRaw);
            }
            else
            {
                if (cap.Frames.Count == 0)
                {
                    // text before the first frame is a header (CSV column names, tool banner): kept for unit/bitrate detection
                    cap.HeaderLines++;
                    if (headerText.Length < 20000) headerText += line + "\n";
                    continue;
                }
                cap.UnparsedCount++;
                if (cap.UnparsedSamples.Count < 40) cap.UnparsedSamples.Add((ln, line.Length > 160 ? line[..160] : line));
            }
        }
        cap.TotalLines = ln;
        if (cap.Format == "unknown")
            cap.Format = headerText.Contains("PCAN", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".trc", StringComparison.OrdinalIgnoreCase)
                ? "PCAN trc v1.x" : path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? "CSV" : "text";

        DetectBitrate(cap, headerText);
        ApplyTimestampUnit(cap, rawTimes, headerText);
        return cap;
    }

    private static void DetectBitrate(CaptureFile cap, string header)
    {
        var m = BitRx.Match(header);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var b)) { cap.HeaderBitrate = b; cap.HeaderBitrateText = m.Value.Trim(); return; }
        m = KbitRx.Match(header);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var k)) { cap.HeaderBitrate = k * 1000; cap.HeaderBitrateText = m.Value.Trim(); }
    }

    /// <summary>
    /// Timestamps are normalised to milliseconds. The unit comes from the header when stated, otherwise from the
    /// smallest gap between frames: at 125k–1M bit/s a classic frame needs at least ~0.05–0.9 ms on the wire.
    /// </summary>
    private static void ApplyTimestampUnit(CaptureFile cap, List<double> raw, string header)
    {
        double scale = 1;
        string unit = "ms", why;
        string h = header.ToLowerInvariant();
        if (cap.Format.StartsWith("PCAN trc")) { why = "PCAN .trc timestamps are milliseconds"; }
        else if (h.Contains("(us)") || h.Contains("[us]") || h.Contains("µs") || h.Contains("usec")) { unit = "us"; scale = 0.001; why = "header states microseconds"; }
        else if (h.Contains("(ms)") || h.Contains("[ms]") || h.Contains("msec")) { why = "header states milliseconds"; }
        else if (h.Contains("(s)") || h.Contains("[s]") || h.Contains("time [sec") || h.Contains("seconds")) { unit = "s"; scale = 1000; why = "header states seconds"; }
        else
        {
            double minGap = double.MaxValue;
            for (int i = 1; i < raw.Count; i++) { var d = raw[i] - raw[i - 1]; if (d > 0 && d < minGap) minGap = d; }
            if (minGap == double.MaxValue) why = "single frame / no gaps — assumed milliseconds";
            else if (minGap < 0.005) { unit = "s"; scale = 1000; why = $"smallest gap {minGap:G4} only plausible in seconds"; }
            else if (minGap >= 20) { unit = "us"; scale = 0.001; why = $"smallest gap {minGap:G4} only plausible in microseconds"; }
            else why = $"smallest gap {minGap:G4} plausible in milliseconds";
        }
        cap.TimestampUnit = unit;
        cap.TimestampUnitReason = why;
        if (raw.Count == 0) return;
        double t0 = raw[0];
        bool nonMonotonic = false;
        for (int i = 0; i < cap.Frames.Count; i++)
        {
            if (i > 0 && raw[i] < raw[i - 1]) nonMonotonic = true;
            cap.Frames[i] = cap.Frames[i] with { TimestampMs = (raw[i] - t0) * scale };
        }
        if (nonMonotonic) cap.Warnings.Add("Timestamps are not monotonic (log wrapped or merged); timing statistics may be affected.");
    }

    public static bool TryParseLine(string line, out CanFrame? frame, out double tsRaw, out bool isError)
    {
        frame = null; tsRaw = 0; isError = false;
        var tokens = line.Replace("\"", " ").Split(Seps, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 3) return false;

        foreach (var t in tokens)
            if (t is "ER" or "ERR" or "Error" or "ERROR" || t.Equals("ErrorFrame", StringComparison.OrdinalIgnoreCase)) { isError = true; break; }

        CanDirection dir = CanDirection.Rx;
        for (int i = 0; i < tokens.Length; i++)
        {
            var t = tokens[i].ToLowerInvariant();
            if (t is "tx" or "transmit" or "sent") { dir = CanDirection.Tx; break; }
            if (t is "rx" or "receive" or "received") { dir = CanDirection.Rx; break; }
        }

        for (int i = 0; i < tokens.Length - 1; i++)
        {
            if (!IsIdToken(tokens[i], out uint id, out bool ext)) continue;
            for (int j = i + 1; j <= Math.Min(i + 4, tokens.Length - 1); j++)
            {
                var tj = tokens[j];
                if (IsSkippable(tj)) continue;
                if (!int.TryParse(tj, NumberStyles.None, CultureInfo.InvariantCulture, out int dlc) || dlc < 0 || dlc > 8) break;
                byte[]? data = ReadBytes(tokens, j + 1, dlc);
                if (data == null) break;
                if (isError) return true;
                tsRaw = FindTimestamp(tokens, i);
                frame = new CanFrame(id, data, 0, dir, ext);
                return true;
            }
        }
        // Fallback: "<time> <id> <b0> <b1> ..." without a DLC column.
        for (int i = 0; i < tokens.Length - 1; i++)
        {
            if (tokens[i].Length is not (3 or 4) || !IsIdToken(tokens[i], out uint id, out bool ext)) continue;
            var bytes = new List<byte>();
            int k = i + 1;
            while (k < tokens.Length && IsSkippable(tokens[k])) k++;
            for (; k < tokens.Length && bytes.Count < 8; k++)
            {
                if (tokens[k].Length != 2 || !Hex.TryParseByte(tokens[k], out var b)) break;
                bytes.Add(b);
            }
            if (bytes.Count == 0 || k < tokens.Length && tokens[k].Length == 2 && Hex.TryParseByte(tokens[k], out _)) continue;
            double ts = FindTimestamp(tokens, i);
            if (double.IsNaN(ts)) continue;
            tsRaw = ts;
            frame = new CanFrame(id, bytes.ToArray(), 0, dir, ext);
            return true;
        }
        return false;
    }

    private static bool IsSkippable(string t) =>
        t is "-" or "DT" or "FD" or "Rx" or "Tx" or "RX" or "TX" or "rx" or "tx" or "d" or "D" or "Std" or "Ext" or "STD" or "EXT";

    private static bool IsIdToken(string t, out uint id, out bool ext)
    {
        id = 0; ext = false;
        var s = t;
        if (s.EndsWith('h') || s.EndsWith('H')) s = s[..^1];
        if (s.EndsWith('x') && s.Length > 1) { ext = true; s = s[..^1]; } // Vector-style "18DAF110x"
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        if (s.Length is < 1 or > 8) return false;
        foreach (var c in s) if (!Uri.IsHexDigit(c)) return false;
        // a pure decimal-looking short token is ambiguous; require at least 3 chars for an ID
        if (s.Length < 3) return false;
        id = uint.Parse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if (s.Length > 4 || id > 0x7FF) ext = true;
        return id <= 0x1FFFFFFF;
    }

    private static byte[]? ReadBytes(string[] tokens, int start, int dlc)
    {
        if (dlc == 0) return Array.Empty<byte>();
        if (start >= tokens.Length) return null;
        // packed "023E000000000000"
        if (tokens[start].Length == dlc * 2 && dlc > 1)
        {
            try { return Convert.FromHexString(tokens[start]); } catch { return null; }
        }
        if (start + dlc > tokens.Length) return null;
        var d = new byte[dlc];
        for (int k = 0; k < dlc; k++)
        {
            var t = tokens[start + k];
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
            if (t.Length is < 1 or > 2 || !byte.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out d[k])) return null;
        }
        return d;
    }

    private static double FindTimestamp(string[] tokens, int idIndex)
    {
        double? withDot = null, lastNum = null;
        for (int k = 0; k < idIndex; k++)
        {
            var t = tokens[k];
            if (t.EndsWith(')')) continue; // trc v1 message index "12)"
            var cm = ClockRx.Match(t);
            if (cm.Success)
            {
                withDot ??= (int.Parse(cm.Groups[1].Value) * 3600 + int.Parse(cm.Groups[2].Value) * 60) * 1000.0
                            + double.Parse(cm.Groups[3].Value, CultureInfo.InvariantCulture) * 1000.0;
                continue;
            }
            if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            {
                if (t.Contains('.') && withDot == null) withDot = v;
                lastNum = v;
            }
        }
        return withDot ?? lastNum ?? double.NaN;
    }
}
