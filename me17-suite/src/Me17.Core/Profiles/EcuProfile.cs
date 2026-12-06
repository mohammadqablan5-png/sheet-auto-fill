using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Me17.Core.Evidence;

namespace Me17.Core.Profiles;

/// <summary>A value with its evidence classification, as stored in ECU_PROFILE.json / MEMORY_MAP.json.</summary>
public sealed class EvidenceValue
{
    [JsonPropertyName("value")] public JsonElement? Value { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "UNKNOWN";
    [JsonPropertyName("source")] public string? Source { get; set; }

    [JsonIgnore] public EvidenceStatus Evidence => EvidenceText.Parse(Status);
    [JsonIgnore] public bool IsVerified => Evidence == EvidenceStatus.Verified;
    [JsonIgnore] public bool HasValue => Value is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined };

    public string? AsString() => Value is { } v ? v.ValueKind switch
    {
        JsonValueKind.String => v.GetString(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => v.GetRawText(),
    } : null;

    public long? AsLong()
    {
        if (Value is not { } v) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.GetInt64();
        if (v.ValueKind == JsonValueKind.String) return ProfileNumbers.ParseLong(v.GetString());
        return null;
    }

    public bool? AsBool() => Value is { ValueKind: JsonValueKind.True } ? true : Value is { ValueKind: JsonValueKind.False } ? false : null;

    public static EvidenceValue Of(object? value, EvidenceStatus status, string source) => new()
    {
        Value = JsonSerializer.SerializeToElement(value),
        Status = EvidenceText.Label(status),
        Source = source,
    };
}

public static class ProfileNumbers
{
    public static long? ParseLong(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim().Replace("_", "");
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h) ? h : null;
        return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    public static uint ParseId(string? s) => (uint)(ParseLong(s) ?? throw new FormatException($"Bad CAN id '{s}'"));
}

public sealed class ProtocolChannel
{
    [JsonPropertyName("txId")] public string TxId { get; set; } = "";
    [JsonPropertyName("rxId")] public string RxId { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "UNKNOWN";
    [JsonPropertyName("source")] public string? Source { get; set; }
}

public sealed class IsoTpProfile
{
    [JsonPropertyName("padding")] public EvidenceValue Padding { get; set; } = new();
    [JsonPropertyName("blockSize")] public int BlockSize { get; set; }
    [JsonPropertyName("stMin")] public int StMin { get; set; }
}

public sealed class TimingProfile
{
    [JsonPropertyName("p2Ms")] public int P2Ms { get; set; } = 1000;
    [JsonPropertyName("p2ExtendedMs")] public int P2ExtendedMs { get; set; } = 20000;
    [JsonPropertyName("maxTotalMs")] public int MaxTotalMs { get; set; } = 120000;
    [JsonPropertyName("interRequestGapMs")] public int InterRequestGapMs { get; set; } = 20;
}

public sealed class RequestSpec
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("request")] public string Request { get; set; } = "";
    [JsonPropertyName("positive")] public string? Positive { get; set; }
    /// <summary>ascii | hex | table | cvn | vin | bcd</summary>
    [JsonPropertyName("decode")] public string Decode { get; set; } = "hex";
    /// <summary>kwp | obd. obd requests go through the same physical link unless obdTxId is set.</summary>
    [JsonPropertyName("protocol")] public string Protocol { get; set; } = "kwp";
    [JsonPropertyName("timeoutMs")] public int? TimeoutMs { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "UNKNOWN";
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("observedResponseMs")] public double? ObservedResponseMs { get; set; }
}

public sealed class ClearDtcProfile
{
    [JsonPropertyName("steps")] public List<RequestSpec> Steps { get; set; } = new();
    [JsonPropertyName("observedDurationMs")] public double? ObservedDurationMs { get; set; }
    [JsonPropertyName("rereadAfterClear")] public bool RereadAfterClear { get; set; } = true;
}

public sealed class KwpProfile
{
    [JsonPropertyName("channel")] public ProtocolChannel Channel { get; set; } = new();
    [JsonPropertyName("isoTp")] public IsoTpProfile IsoTp { get; set; } = new();
    [JsonPropertyName("timing")] public TimingProfile Timing { get; set; } = new();
    [JsonPropertyName("testerPresent")] public RequestSpec TesterPresent { get; set; } = new();
    [JsonPropertyName("identification")] public List<RequestSpec> Identification { get; set; } = new();
    [JsonPropertyName("readDtc")] public RequestSpec ReadDtc { get; set; } = new();
    [JsonPropertyName("dtcFormat")] public EvidenceValue DtcFormat { get; set; } = new();
    [JsonPropertyName("clearDtc")] public ClearDtcProfile ClearDtc { get; set; } = new();
}

public sealed class CcpProfile
{
    [JsonPropertyName("channel")] public ProtocolChannel Channel { get; set; } = new();
    [JsonPropertyName("stationAddress")] public EvidenceValue StationAddress { get; set; } = new();
    [JsonPropertyName("addressByteOrder")] public EvidenceValue AddressByteOrder { get; set; } = new();
    [JsonPropertyName("addressExtension")] public EvidenceValue AddressExtension { get; set; } = new();
    [JsonPropertyName("uploadMethod")] public EvidenceValue UploadMethod { get; set; } = new();
    [JsonPropertyName("seedKeyRequired")] public EvidenceValue SeedKeyRequired { get; set; } = new();
    /// <summary>CCP GET_SEED resource mask (from the GET_SEED CRO in the read capture). Never assumed.</summary>
    [JsonPropertyName("seedResource")] public EvidenceValue SeedResource { get; set; } = new();
    [JsonPropertyName("pflashLogicalStart")] public EvidenceValue PflashLogicalStart { get; set; } = new();
    [JsonPropertyName("dflashLogicalStart")] public EvidenceValue DflashLogicalStart { get; set; } = new();
    [JsonPropertyName("timeoutMs")] public int TimeoutMs { get; set; } = 250;
}

public sealed class ProgrammingStep
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    /// <summary>Hex template. Placeholders: {ADDR24} {ADDR32} {SIZE24} {SIZE32} {DATA} {KEY}</summary>
    [JsonPropertyName("request")] public string? Request { get; set; }
    [JsonPropertyName("positive")] public string? Positive { get; set; }
    /// <summary>request | seed | key | download | transfer | exit | reset | delay | verify</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "request";
    [JsonPropertyName("timeoutMs")] public int? TimeoutMs { get; set; }
    [JsonPropertyName("delayMs")] public int? DelayMs { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "UNKNOWN";
    [JsonPropertyName("source")] public string? Source { get; set; }
}

public sealed class ProgrammingProfile
{
    [JsonPropertyName("protocol")] public string Protocol { get; set; } = "kwp";
    [JsonPropertyName("sequence")] public List<ProgrammingStep> Sequence { get; set; } = new();
    [JsonPropertyName("securityAccess")] public EvidenceValue SecurityAccess { get; set; } = new();
    [JsonPropertyName("requiredTimeDelayMs")] public EvidenceValue RequiredTimeDelayMs { get; set; } = new();
    [JsonPropertyName("transferBlockSize")] public EvidenceValue TransferBlockSize { get; set; } = new();
    [JsonPropertyName("dataFormatIdentifier")] public EvidenceValue DataFormatIdentifier { get; set; } = new();
    [JsonPropertyName("checksum")] public EvidenceValue Checksum { get; set; } = new();
    [JsonPropertyName("recoveryProcedure")] public EvidenceValue RecoveryProcedure { get; set; } = new();
    [JsonPropertyName("minBatteryVolts")] public double MinBatteryVolts { get; set; } = 12.5;
}

public sealed class OperationPolicy
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "UNKNOWN";
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

public sealed class EcuProfile
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("ecu")] public Dictionary<string, EvidenceValue> Ecu { get; set; } = new();
    [JsonPropertyName("bus")] public Dictionary<string, EvidenceValue> Bus { get; set; } = new();
    [JsonPropertyName("kwp2000")] public KwpProfile Kwp2000 { get; set; } = new();
    [JsonPropertyName("ccp")] public CcpProfile Ccp { get; set; } = new();
    [JsonPropertyName("programming")] public ProgrammingProfile Programming { get; set; } = new();
    [JsonPropertyName("operations")] public Dictionary<string, OperationPolicy> Operations { get; set; } = new();
    [JsonPropertyName("simulator")] public Dictionary<string, string> Simulator { get; set; } = new();
    [JsonPropertyName("notes")] public List<string> Notes { get; set; } = new();

    [JsonIgnore] public MemoryMapDocument? MemoryMap { get; set; }
    [JsonIgnore] public string? SourcePath { get; set; }

    public int Bitrate => (int)(Bus.TryGetValue("bitrate", out var b) ? b.AsLong() ?? 500000 : 500000);

    public string? EcuString(string key) => Ecu.TryGetValue(key, out var v) ? v.AsString() : null;
    public long? EcuLong(string key) => Ecu.TryGetValue(key, out var v) ? v.AsLong() : null;

    public OperationPolicy Policy(string op) => Operations.TryGetValue(op, out var p) ? p : new OperationPolicy { Enabled = false, Reason = "Not defined in profile" };

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
    };

    public static EcuProfile Load(string profilePath, string? memoryMapPath = null)
    {
        var p = JsonSerializer.Deserialize<EcuProfile>(File.ReadAllText(profilePath), Json)
                ?? throw new InvalidDataException("Empty profile");
        p.SourcePath = profilePath;
        memoryMapPath ??= Path.Combine(Path.GetDirectoryName(profilePath)!, "MEMORY_MAP.json");
        if (File.Exists(memoryMapPath)) p.MemoryMap = MemoryMapDocument.Load(memoryMapPath);
        return p;
    }

    /// <summary>Finds every ECU_PROFILE.json below the given folders.</summary>
    public static List<EcuProfile> Discover(params string[] roots)
    {
        var list = new List<EcuProfile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Where(Directory.Exists))
            foreach (var f in Directory.EnumerateFiles(root, "ECU_PROFILE.json", SearchOption.AllDirectories))
            {
                try
                {
                    var p = Load(f);
                    if (seen.Add(p.Id)) list.Add(p);
                }
                catch { /* a broken profile must not stop the app; reported by the profile validator */ }
            }
        return list;
    }
}

public sealed class MemoryRegionDef
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("physicalStart")] public string? PhysicalStart { get; set; }
    [JsonPropertyName("size")] public string? Size { get; set; }
    [JsonPropertyName("aliases")] public List<string> Aliases { get; set; } = new();
    [JsonPropertyName("status")] public string Status { get; set; } = "UNKNOWN";
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("sectors")] public List<SectorDef> Sectors { get; set; } = new();
    [JsonPropertyName("writable")] public bool Writable { get; set; }
    [JsonPropertyName("notes")] public string? Notes { get; set; }

    [JsonIgnore] public long? Start => ProfileNumbers.ParseLong(PhysicalStart);
    [JsonIgnore] public long? Length => ProfileNumbers.ParseLong(Size);
}

public sealed class SectorDef
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("offset")] public string Offset { get; set; } = "0";
    [JsonPropertyName("size")] public string Size { get; set; } = "0";
    [JsonPropertyName("label")] public string? Label { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "UNKNOWN";

    [JsonIgnore] public long OffsetValue => ProfileNumbers.ParseLong(Offset) ?? 0;
    [JsonIgnore] public long SizeValue => ProfileNumbers.ParseLong(Size) ?? 0;
}

public sealed class LogicalMappingDef
{
    [JsonPropertyName("protocol")] public string Protocol { get; set; } = "";
    [JsonPropertyName("region")] public string Region { get; set; } = "";
    [JsonPropertyName("logicalStart")] public string? LogicalStart { get; set; }
    [JsonPropertyName("fileOffset")] public string? FileOffset { get; set; }
    [JsonPropertyName("length")] public string? Length { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "UNKNOWN";
    [JsonPropertyName("source")] public string? Source { get; set; }
}

public sealed class MemoryMapDocument
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
    [JsonPropertyName("mcu")] public string Mcu { get; set; } = "";
    [JsonPropertyName("regions")] public List<MemoryRegionDef> Regions { get; set; } = new();
    [JsonPropertyName("logicalMappings")] public List<LogicalMappingDef> LogicalMappings { get; set; } = new();
    [JsonPropertyName("notes")] public List<string> Notes { get; set; } = new();

    public MemoryRegionDef? Region(string name) =>
        Regions.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));

    public static MemoryMapDocument Load(string path) =>
        JsonSerializer.Deserialize<MemoryMapDocument>(File.ReadAllText(path), EcuProfile.Json) ?? new MemoryMapDocument();
}
