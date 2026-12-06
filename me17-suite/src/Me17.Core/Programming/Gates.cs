using Me17.Core.Engine;
using Me17.Core.Evidence;
using Me17.Core.Memory;
using Me17.Core.Profiles;

namespace Me17.Core.Programming;

public sealed record GateCheck(string Name, bool Passed, string Detail);

public sealed record GateResult(string Operation, bool Open, List<GateCheck> Checks)
{
    public string Summary => Open ? "All preconditions satisfied." :
        "Blocked: " + string.Join("; ", Checks.Where(c => !c.Passed).Select(c => c.Name));
}

public sealed class GateContext
{
    public EcuProfile Profile { get; init; } = null!;
    public bool Connected { get; init; }
    public bool Passive { get; init; }
    public bool Simulator { get; init; }
    public ISeedKeyProvider? KeyProvider { get; init; }
    public double? BatteryVolts { get; init; }
    public MemoryImage? FileToWrite { get; init; }
    public BackupEntry? Backup { get; init; }
    public bool BackupVerified { get; init; }
    public string? EcuSerial { get; init; }
}

/// <summary>
/// Safety gates. Every memory operation is evaluated here; buttons in the UI are enabled only when the gate is open
/// and the reasons are displayed when it is not. Facts must be VERIFIED — INFERRED is never enough.
/// </summary>
public static class Gates
{
    static bool V(EvidenceValue v) => v.IsVerified && v.HasValue;

    public static GateResult ReadMemory(GateContext c, string region)
    {
        var p = c.Profile;
        var op = region == "DFLASH" ? "readDflash" : "readFlash";
        var pol = p.Policy(op);
        var checks = new List<GateCheck>
        {
            new("Operation enabled in profile", pol.Enabled, pol.Reason ?? pol.Status),
            new("Connected (active mode)", c.Connected && !c.Passive, c.Passive ? "passive monitoring" : c.Connected ? "ok" : "not connected"),
            new("CCP channel VERIFIED", EvidenceText.Parse(p.Ccp.Channel.Status) == EvidenceStatus.Verified, p.Ccp.Channel.Status),
            new("CCP station address VERIFIED", V(p.Ccp.StationAddress), p.Ccp.StationAddress.Status),
            new("CCP address byte order VERIFIED", V(p.Ccp.AddressByteOrder), p.Ccp.AddressByteOrder.Status),
            new("CCP address extension VERIFIED", V(p.Ccp.AddressExtension), p.Ccp.AddressExtension.Status),
            new($"{region} logical start address VERIFIED", V(region == "DFLASH" ? p.Ccp.DflashLogicalStart : p.Ccp.PflashLogicalStart),
                (region == "DFLASH" ? p.Ccp.DflashLogicalStart : p.Ccp.PflashLogicalStart).Status),
            new("CCP access requirement known", p.Ccp.SeedKeyRequired.IsVerified && p.Ccp.SeedKeyRequired.HasValue, p.Ccp.SeedKeyRequired.Status),
        };
        if (p.Ccp.SeedKeyRequired.AsBool() == true)
        {
            checks.Add(new("CCP seed resource VERIFIED", V(p.Ccp.SeedResource), p.Ccp.SeedResource.Status));
            checks.Add(KeyCheck(c));
        }
        return new GateResult(op, checks.All(x => x.Passed), checks);
    }

    private static GateCheck KeyCheck(GateContext c) =>
        c.KeyProvider == null ? new("Authorised key provider", false, "none installed (plugins folder)")
        : c.KeyProvider.SimulatorOnly && !c.Simulator ? new("Authorised key provider", false, $"{c.KeyProvider.Name} is simulator-only")
        : new("Authorised key provider", true, c.KeyProvider.Name);

    public static GateResult WriteMemory(GateContext c, string region)
    {
        var p = c.Profile;
        var op = region == "DFLASH" ? "writeDflash" : "writeFlash";
        var pol = p.Policy(op);
        var seq = p.Programming.Sequence;
        var unverifiedSteps = seq.Where(s => EvidenceText.Parse(s.Status) != EvidenceStatus.Verified).Select(s => s.Name).ToList();
        var mm = p.MemoryMap;
        bool mapping = mm?.LogicalMappings.Any(m => m.Protocol == "kwp-download" && m.Region == region && EvidenceText.Parse(m.Status) == EvidenceStatus.Verified) == true;
        long? size = mm?.Region(region)?.Length;
        var checks = new List<GateCheck>
        {
            new("Operation enabled in profile", pol.Enabled, pol.Reason ?? pol.Status),
            new("Connected (active mode)", c.Connected && !c.Passive, c.Passive ? "passive monitoring" : c.Connected ? "ok" : "not connected"),
            new("Programming sequence VERIFIED", seq.Count > 0 && unverifiedSteps.Count == 0,
                seq.Count == 0 ? "no sequence in profile" : unverifiedSteps.Count > 0 ? "unverified: " + string.Join(", ", unverifiedSteps) : "ok"),
            new("Security access VERIFIED", V(p.Programming.SecurityAccess), p.Programming.SecurityAccess.Status),
            KeyCheck(c),
            new("Download address mapping VERIFIED", mapping, mapping ? "ok" : "no VERIFIED kwp-download mapping in MEMORY_MAP.json"),
            new("Checksum procedure VERIFIED", V(p.Programming.Checksum), p.Programming.Checksum.Status),
            new("Recovery procedure VERIFIED", V(p.Programming.RecoveryProcedure), p.Programming.RecoveryProcedure.Status),
            new("Read-back verification available", ReadMemory(c, region).Open, "write is only accepted when it can be read back and compared"),
            new("Backup of this ECU exists and is intact", c.Backup != null && c.BackupVerified,
                c.Backup == null ? "no backup for the connected ECU" : c.BackupVerified ? c.Backup.Path : "backup hash mismatch"),
            new("File loaded with correct size", c.FileToWrite != null && size != null && c.FileToWrite.Size == size,
                c.FileToWrite == null ? "no file" : $"{c.FileToWrite.Size:N0} B vs {size:N0} B"),
            new("File fully defined (no padded/reference bytes)", c.FileToWrite != null && c.FileToWrite.Count(ByteSource.Missing) == 0,
                c.FileToWrite == null ? "no file" : $"{c.FileToWrite.Count(ByteSource.Missing):N0} missing bytes"),
            new($"Battery ≥ {p.Programming.MinBatteryVolts:F1} V", c.BatteryVolts is double v && v >= p.Programming.MinBatteryVolts,
                c.BatteryVolts is double vv ? $"{vv:F2} V" : "voltage not measurable"),
        };
        return new GateResult(op, checks.All(x => x.Passed), checks);
    }
}
