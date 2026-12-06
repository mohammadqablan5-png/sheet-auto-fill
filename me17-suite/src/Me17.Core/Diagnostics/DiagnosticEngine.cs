using System.Globalization;
using System.Text;
using System.Text.Json;
using Me17.Core.Engine;
using Me17.Core.Evidence;
using Me17.Core.Profiles;
using Me17.Core.Protocols;
using Me17.Core.Protocols.Kwp2000;
using Me17.Core.Protocols.Obd2;

namespace Me17.Core.Diagnostics;

public sealed record IdentityField(string Name, string? Value, string? RawHex, string Origin, string Status, string Source, double? ResponseMs);

public sealed record IdentificationResult(List<IdentityField> Fields, DateTime Time, double? AvgResponseMs);

public sealed record DtcEntry(int Index, string Code, ushort RawCode, byte Status, string StatusText, string? Description, string RawHex, bool Duplicate);

public sealed record DtcReport(DateTime Time, string Request, string? RawResponse, int Declared, List<DtcEntry> Dtcs, string? Consistency,
                               bool Positive, string? Error, double? ResponseMs, string Format);

public sealed record ClearStep(string Request, string? Response, bool Positive, int PendingCount, double ElapsedMs, string? Nrc);

public sealed record ClearResult(bool Success, List<ClearStep> Steps, DtcReport? After, string Message);

/// <summary>Generic SAE J2012 descriptions (only codes whose meaning is standardised are listed).</summary>
public sealed class DtcDictionary
{
    private readonly Dictionary<string, string> _d = new(StringComparer.OrdinalIgnoreCase);
    public string Source { get; private set; } = "none";
    public static DtcDictionary Load(string? path)
    {
        var d = new DtcDictionary();
        if (path != null && File.Exists(path))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            d.Source = doc.RootElement.TryGetProperty("source", out var s) ? s.GetString() ?? path : path;
            foreach (var p in doc.RootElement.GetProperty("codes").EnumerateObject()) d._d[p.Name] = p.Value.GetString() ?? "";
        }
        return d;
    }
    public string? Describe(string code) => _d.TryGetValue(code, out var v) ? v : null;
    public int Count => _d.Count;
}

public sealed class DiagnosticEngine
{
    private readonly EcuSession _s;
    private readonly DtcDictionary _dict;
    public DiagnosticEngine(EcuSession session, DtcDictionary dict) { _s = session; _dict = dict; }

    public IdentificationResult Identify(CancellationToken ct = default)
    {
        var kwp = _s.RequireKwp();
        var p = _s.Profile;
        var fields = new List<IdentityField>();
        string Pv(string key) => p.Ecu.TryGetValue(key, out var v) ? v.Status : "UNKNOWN";
        string Ps(string key) => p.Ecu.TryGetValue(key, out var v) ? v.Source ?? "ECU_PROFILE.json" : "ECU_PROFILE.json";
        fields.Add(new IdentityField("ECU Type", p.EcuString("family") is string fam ? $"{p.EcuString("manufacturer")} {fam}" : p.DisplayName, null, "PROFILE", Pv("family"), Ps("family"), null));
        fields.Add(new IdentityField("MCU Type", p.EcuString("mcu"), null, "PROFILE", Pv("mcu"), Ps("mcu"), null));

        var times = new List<double>();
        foreach (var spec in p.Kwp2000.Identification.Where(x => x.Enabled))
        {
            ct.ThrowIfCancellationRequested();
            var req = Hex.Parse(spec.Request);
            var timing = spec.TimeoutMs is int to ? kwp.Timing with { P2Ms = to } : null;
            var r = kwp.Request(req, ct, timing);
            if (r.Positive) times.Add(r.ElapsedMs);
            string? value = null, raw = null;
            string status = r.Positive ? "VERIFIED" : "UNKNOWN";
            if (r.Positive && r.Payload != null)
            {
                int skip = Math.Min(req.Length, r.Payload.Length);
                // 1A xx -> 5A xx data ; 09 06 -> 49 06 data
                var body = r.Payload.AsSpan(skip);
                raw = Hex.Format(body);
                value = spec.Decode switch
                {
                    "ascii" => Hex.AsciiOrNull(body) ?? raw,
                    "cvn" => string.Join(", ", Obd2.ParseCvn(r.Payload)),
                    "vin" => Obd2.ParseVin(r.Payload) ?? raw,
                    "table" => DecodeTable(body),
                    _ => raw,
                };
            }
            else value = r.TimedOut ? "no response" : $"NRC 0x{r.Nrc:X2} {r.NrcText}";
            fields.Add(new IdentityField(spec.Name, value, raw, r.Positive ? "ECU" : "—", r.Positive ? status : (r.TimedOut ? "UNKNOWN" : "TEST REQUIRED"),
                $"{spec.Request} → {(r.Positive ? Hex.Format(r.Payload!.AsSpan(0, Math.Min(2, r.Payload!.Length))) : r.ToString())} (profile: {spec.Status})", r.ElapsedMs));
            Thread.Sleep(p.Kwp2000.Timing.InterRequestGapMs);
        }
        if (!fields.Any(f => f.Name == "VIN"))
            fields.Add(new IdentityField("VIN", null, null, "—", "UNKNOWN", "No verified VIN request in the captures", null));
        double? avg = times.Count > 0 ? times.Average() : null;
        fields.Add(new IdentityField("Connection Status", _s.Connection?.Message, null, "ECU", "VERIFIED", "live", _s.Connection?.ResponseMs));
        fields.Add(new IdentityField("Response Time", avg is double a ? $"{a:F1} ms (avg over {times.Count})" : "—", null, "COMPUTED", "VERIFIED", "measured", avg));
        return new IdentificationResult(fields, DateTime.Now, avg);
    }

    /// <summary>1A 80 table: shows printable runs and keeps the raw bytes (layout not documented — not interpreted further).</summary>
    public static string DecodeTable(ReadOnlySpan<byte> body)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        foreach (var b in body)
        {
            if (b is >= 0x20 and < 0x7F) sb.Append((char)b);
            else { if (sb.Length >= 3) parts.Add(sb.ToString().Trim()); sb.Clear(); }
        }
        if (sb.Length >= 3) parts.Add(sb.ToString().Trim());
        return parts.Count > 0 ? string.Join(" | ", parts.Where(s => s.Length > 0)) : Hex.Format(body);
    }

    public DtcReport ReadDtc(CancellationToken ct = default)
    {
        var kwp = _s.RequireKwp();
        var spec = _s.Profile.Kwp2000.ReadDtc;
        var req = Hex.Parse(spec.Request);
        var r = kwp.Request(req, ct);
        if (!r.Positive)
            return new DtcReport(DateTime.Now, spec.Request, r.Payload != null ? Hex.Format(r.Payload) : null, 0, new(), null, false,
                r.TimedOut ? "No response" : $"NRC 0x{r.Nrc:X2} {r.NrcText}", r.ElapsedMs, _s.Profile.Kwp2000.DtcFormat.AsString() ?? "kwp-2byte+status");
        return ParseDtc(spec.Request, r.Payload!, r.ElapsedMs);
    }

    public DtcReport ParseDtc(string request, byte[] payload, double? ms)
    {
        var (n, list, issue) = Kwp.ParseDtcResponse(payload);
        var seen = new HashSet<ushort>();
        var entries = new List<DtcEntry>();
        int i = 0;
        foreach (var (code, st) in list)
        {
            var text = Obd2.DtcToText(code);
            bool dup = !seen.Add(code);
            entries.Add(new DtcEntry(i++, text, code, st, StatusText(st), _dict.Describe(text),
                $"{code >> 8:X2} {code & 0xFF:X2} {st:X2}", dup));
        }
        return new DtcReport(DateTime.Now, request, Hex.Format(payload), n, entries, issue, true, null, ms,
            _s.Profile.Kwp2000.DtcFormat.AsString() ?? "kwp-2byte+status");
    }

    /// <summary>
    /// The status byte layout of this ECU is not documented in the captures. Only the raw value is authoritative;
    /// the bit names follow the common KWP2000 (ISO 14230-3) statusOfDTC definition and are marked as such.
    /// </summary>
    public static string StatusText(byte st)
    {
        var parts = new List<string>();
        if ((st & 0x80) != 0) parts.Add("warning lamp");
        int storage = (st >> 5) & 3;
        parts.Add(storage switch { 0 => "no fault present", 1 => "fault not present now", 2 => "fault present now", _ => "fault present & stored" });
        return $"0x{st:X2} ({string.Join(", ", parts)} — INFERRED)";
    }

    public ClearResult ClearDtc(CancellationToken ct = default)
    {
        var kwp = _s.RequireKwp();
        var cfg = _s.Profile.Kwp2000.ClearDtc;
        var steps = new List<ClearStep>();
        foreach (var spec in cfg.Steps)
        {
            var req = Hex.Parse(spec.Request);
            var t = kwp.Timing with { P2ExtendedMs = Math.Max(kwp.Timing.P2ExtendedMs, spec.TimeoutMs ?? 0) };
            var r = kwp.Request(req, ct, t);
            steps.Add(new ClearStep(spec.Request, r.Payload != null ? Hex.Format(r.Payload) : null, r.Positive, r.PendingCount, r.ElapsedMs,
                r.Nrc is byte n ? $"0x{n:X2} {r.NrcText}" : null));
            if (spec.Positive != null && r.Positive && !Hex.Format(r.Payload!).StartsWith(Hex.Format(Hex.Parse(spec.Positive))))
                return new ClearResult(false, steps, null, $"Unexpected positive response to {spec.Request}: {Hex.Format(r.Payload!)}");
            if (!r.Positive)
                return new ClearResult(false, steps, null, r.TimedOut
                    ? $"No final response to {spec.Request} after {r.ElapsedMs / 1000:F1} s ({r.PendingCount}× pending)"
                    : $"{spec.Request} rejected: NRC 0x{r.Nrc:X2} {r.NrcText}");
        }
        DtcReport? after = cfg.RereadAfterClear ? ReadDtc(ct) : null;
        string msg = after == null ? "Clear accepted by ECU." :
            after.Positive ? (after.Dtcs.Count == 0 ? "Clear confirmed: re-read returned 0 DTCs." : $"Clear accepted, but {after.Dtcs.Count} DTC(s) are present again (active faults re-detected).")
            : "Clear accepted, but the verification read failed: " + after.Error;
        return new ClearResult(true, steps, after, msg);
    }

    public static void SaveDtcReport(DtcReport r, IdentificationResult? id, string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".json") { File.WriteAllText(path, JsonSerializer.Serialize(new { identification = id, dtc = r }, new JsonSerializerOptions { WriteIndented = true })); return; }
        if (ext == ".csv")
        {
            var sb = new StringBuilder("index,code,raw_code,status,status_text,description,raw_hex,duplicate\n");
            foreach (var d in r.Dtcs)
                sb.AppendLine(string.Join(",", d.Index, d.Code, $"0x{d.RawCode:X4}", $"0x{d.Status:X2}", Q(d.StatusText), Q(d.Description ?? ""), d.RawHex, d.Duplicate));
            File.WriteAllText(path, sb.ToString());
            return;
        }
        var t = new StringBuilder();
        t.AppendLine("ME17 Suite — DTC report");
        t.AppendLine($"Time: {r.Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");
        if (id != null) foreach (var f in id.Fields.Where(f => f.Value != null)) t.AppendLine($"{f.Name}: {f.Value} [{f.Origin}/{f.Status}]");
        t.AppendLine($"Request: {r.Request}");
        t.AppendLine($"Raw response: {r.RawResponse}");
        t.AppendLine($"Declared count: {r.Declared}, decoded: {r.Dtcs.Count}{(r.Consistency != null ? "  WARNING: " + r.Consistency : "")}");
        foreach (var d in r.Dtcs)
            t.AppendLine($"{d.Index + 1,3}. {d.Code}  raw {d.RawHex}  status {d.StatusText}{(d.Duplicate ? "  [DUPLICATE]" : "")}  {d.Description}");
        File.WriteAllText(path, t.ToString());
        static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
    }
}
