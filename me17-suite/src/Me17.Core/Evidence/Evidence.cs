namespace Me17.Core.Evidence;

/// <summary>
/// Classification attached to every fact the tool knows about an ECU.
/// The UI and the safety gates read this; nothing marked anything other than
/// <see cref="Verified"/> may unlock a memory-modifying operation.
/// </summary>
public enum EvidenceStatus
{
    /// <summary>Proven by a raw capture or by a live ECU response.</summary>
    Verified,
    /// <summary>Deduced from related evidence (datasheet, consistent pattern) but not observed directly.</summary>
    Inferred,
    /// <summary>Not known.</summary>
    Unknown,
    /// <summary>Has to be confirmed on a real ECU / bench before it can be relied on.</summary>
    TestRequired,
}

/// <summary>Where a displayed value came from.</summary>
public enum ValueOrigin
{
    /// <summary>Read from the ECU during this session.</summary>
    Ecu,
    /// <summary>Predefined in the ECU profile (not read from the ECU).</summary>
    Profile,
    /// <summary>Extracted from an imported capture.</summary>
    Capture,
    /// <summary>Calculated locally (hash, size, ...).</summary>
    Computed,
}

public sealed record Fact(string Key, string? Value, EvidenceStatus Status, ValueOrigin Origin, string Source)
{
    public static Fact FromEcu(string key, string? value, string source) =>
        new(key, value, EvidenceStatus.Verified, ValueOrigin.Ecu, source);

    public static Fact FromProfile(string key, string? value, EvidenceStatus status, string source) =>
        new(key, value, status, ValueOrigin.Profile, source);
}

public static class EvidenceText
{
    public static string Label(EvidenceStatus s) => s switch
    {
        EvidenceStatus.Verified => "VERIFIED",
        EvidenceStatus.Inferred => "INFERRED",
        EvidenceStatus.Unknown => "UNKNOWN",
        EvidenceStatus.TestRequired => "TEST REQUIRED",
        _ => s.ToString(),
    };

    public static EvidenceStatus Parse(string? s) => (s ?? "").Trim().ToUpperInvariant().Replace('_', ' ') switch
    {
        "VERIFIED" => EvidenceStatus.Verified,
        "INFERRED" => EvidenceStatus.Inferred,
        "TEST REQUIRED" or "TESTREQUIRED" => EvidenceStatus.TestRequired,
        _ => EvidenceStatus.Unknown,
    };
}
