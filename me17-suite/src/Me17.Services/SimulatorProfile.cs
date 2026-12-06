using System.Text.Json;
using Me17.Core.Evidence;
using Me17.Core.Memory;
using Me17.Core.Profiles;
using Me17.Core.Simulation;

namespace Me17.Services;

/// <summary>
/// When the Simulator is selected the facts that only the simulator model defines (CCP station, address map,
/// a simulator programming sequence) are overlaid on a COPY of the real profile, with source "simulator model".
/// The real ECU_PROFILE.json is never modified, so none of this can unlock an operation on real hardware.
/// </summary>
public static class SimulatorProfile
{
    public const string Src = "SIMULATOR MODEL — not valid for a real ECU";

    public static EcuProfile Overlay(EcuProfile real, SimulatorConfig sim)
    {
        var json = JsonSerializer.Serialize(real, EcuProfile.Json);
        var p = JsonSerializer.Deserialize<EcuProfile>(json, EcuProfile.Json)!;
        p.MemoryMap = JsonSerializer.Deserialize<MemoryMapDocument>(JsonSerializer.Serialize(real.MemoryMap ?? new MemoryMapDocument(), EcuProfile.Json), EcuProfile.Json);
        p.DisplayName = real.DisplayName + " [SIMULATOR]";
        var V = EvidenceStatus.Verified;
        p.Ccp.Channel.Status = "VERIFIED";
        p.Ccp.StationAddress = EvidenceValue.Of($"0x{sim.StationAddress:X4}", V, Src);
        p.Ccp.AddressByteOrder = EvidenceValue.Of(sim.CcpOrder.ToString(), V, Src);
        p.Ccp.PflashLogicalStart = EvidenceValue.Of($"0x{sim.PflashLogical:X8}", V, Src);
        p.Ccp.DflashLogicalStart = EvidenceValue.Of($"0x{sim.DflashLogical:X8}", V, Src);
        p.Ccp.SeedKeyRequired = EvidenceValue.Of(sim.CcpSeedKeyRequired, V, Src);
        p.Ccp.AddressExtension = EvidenceValue.Of(0, V, Src);
        p.Ccp.SeedResource = EvidenceValue.Of("0x02", V, Src);
        foreach (var op in new[] { "readFlash", "readDflash", "writeFlash" })
            p.Operations[op] = new OperationPolicy { Enabled = true, Status = "VERIFIED", Reason = Src };
        p.Operations["writeDflash"] = new OperationPolicy { Enabled = false, Status = "UNKNOWN", Reason = "no DFLASH programming model" };

        if (sim.ProgrammingModel)
        {
            p.Programming.SecurityAccess = EvidenceValue.Of("27 01 / 27 02 (simulator)", V, Src);
            p.Programming.Checksum = EvidenceValue.Of("read-back SHA-256 compare", V, Src);
            p.Programming.RecoveryProcedure = EvidenceValue.Of("simulator can be reset at any time", V, Src);
            p.Programming.RequiredTimeDelayMs = EvidenceValue.Of((long)(sim.SecurityLockoutMs * sim.TimeScale) + 50, V, Src);
            p.Programming.Sequence = new()
            {
                new() { Name = "Programming session", Request = "10 85", Positive = "50 85", Status = "VERIFIED", Source = Src },
                new() { Name = "Request seed", Kind = "seed", Request = "27 01", Positive = "67 01", Status = "VERIFIED", Source = Src },
                new() { Name = "Send key", Kind = "key", Request = "27 02 {KEY}", Positive = "67 02", Status = "VERIFIED", Source = Src },
                new() { Name = "Erase", Request = "31 FF", Positive = "71 FF", TimeoutMs = 10000, Status = "VERIFIED", Source = Src },
                new() { Name = "Download", Kind = "download", Request = "34 {ADDR24} 00 {SIZE24}", Positive = "74", Status = "VERIFIED", Source = Src },
                new() { Name = "ECU reset", Request = "11 01", Positive = "51", Status = "VERIFIED", Source = Src },
            };
            p.MemoryMap!.LogicalMappings.RemoveAll(m => m.Protocol == "kwp-download");
            p.MemoryMap.LogicalMappings.Add(new LogicalMappingDef
            {
                Protocol = "kwp-download", Region = "PFLASH", LogicalStart = "0x000000", FileOffset = "0x0",
                Length = $"0x{sim.Pflash.Length:X}", Status = "VERIFIED", Source = Src,
            });
        }
        return p;
    }

    public static SimulatorConfig DefaultConfig(EcuProfile profile, byte[]? pflash)
    {
        long pf = profile.MemoryMap?.Region("PFLASH")?.Length ?? 0x100000;
        long df = profile.MemoryMap?.Region("DFLASH")?.Length ?? 0x4000;
        var cfg = new SimulatorConfig
        {
            Pflash = pflash != null && pflash.Length == pf ? (byte[])pflash.Clone() : Synthetic((int)pf, 0x5EED),
            Dflash = Synthetic((int)df, 0xDF),
            ProgrammingModel = true,
            Identification = new()
            {
                [0x8C] = "SIM-SN-000001"u8.ToArray(),
                [0x91] = "SIM-HW-0000"u8.ToArray(),
                [0x94] = "SIM-SW-0000"u8.ToArray(),
                [0x80] = Enumerable.Concat(new byte[] { 0x00, 0x01 }, "SIMULATOR ID TABLE"u8.ToArray()).Concat(new byte[] { 0x00, 0xFF }).ToArray(),
            },
            Dtcs = new() { (0x0300, 0xE0), (0x0171, 0x60), (0x0300, 0xE0) },
        };
        foreach (var kv in profile.Simulator)
            if (kv.Key.StartsWith("1A") && kv.Key.Length == 4) cfg.Identification[Convert.ToByte(kv.Key[2..], 16)] = System.Text.Encoding.ASCII.GetBytes(kv.Value);
        if (profile.Kwp2000.ClearDtc.ObservedDurationMs is double d) cfg.ClearDtcDurationMs = d;
        var pad = profile.Kwp2000.IsoTp.Padding.AsLong();
        cfg.Padding = pad is long p ? (byte)p : null;
        return cfg;
    }

    /// <summary>Deterministic pseudo-random content with erased areas, so hex views and diffs look realistic.</summary>
    public static byte[] Synthetic(int size, int seed)
    {
        var r = new Random(seed);
        var b = new byte[size];
        r.NextBytes(b);
        for (int o = size / 2; o < size * 5 / 8 && o < size; o++) b[o] = 0xFF;
        return b;
    }
}
