using Me17.Core.Can;
using Me17.Core.Engine;
using Me17.Core.Evidence;
using Me17.Core.Memory;
using Me17.Core.Profiles;
using Me17.Core.Programming;
using Me17.Services;
using System.Text.Json.Nodes;

namespace Me17.Tests;

public class ProfileTests
{
    [Fact]
    public void RealProfileReflectsTheCapturesAndNothingIsOverclaimed()
    {
        var p = TestKit.RealProfile();
        Assert.Equal("0x7E0", p.Kwp2000.Channel.TxId);
        Assert.Equal("0x7E8", p.Kwp2000.Channel.RxId);
        Assert.Equal("0x6A0", p.Ccp.Channel.TxId);
        Assert.Equal("0x6A1", p.Ccp.Channel.RxId);
        Assert.Equal(500000, p.Bitrate);
        Assert.Equal("18 00 FF 00", p.Kwp2000.ReadDtc.Request);
        Assert.Equal(new[] { "10 90", "14 FF 00" }, p.Kwp2000.ClearDtc.Steps.Select(x => x.Request));
        foreach (var r in new[] { "1A 8C", "1A 91", "1A 94", "1A 80", "09 06" })
            Assert.Contains(p.Kwp2000.Identification, x => x.Request == r);
        Assert.Equal(0x100000, p.MemoryMap!.Region("PFLASH")!.Length);
        Assert.Equal(0x4000, p.MemoryMap.Region("DFLASH")!.Length);
        // No fact is VERIFIED until the raw capture confirms it, and nothing unlocks memory operations
        Assert.DoesNotContain(p.Ecu.Values, v => v.IsVerified);
        Assert.False(p.Policy("readFlash").Enabled);
        Assert.False(p.Policy("writeFlash").Enabled);
        Assert.Empty(p.Programming.Sequence);
        Assert.Empty(p.MemoryMap.LogicalMappings);
    }

    [Fact]
    public void LogicalAddressesAreNeverAssumedPhysical()
    {
        var map = new MemoryMapDocument();
        map.Regions.Add(new MemoryRegionDef { Name = "PFLASH", PhysicalStart = "0x80000000", Size = "0x100000" });
        map.LogicalMappings.Add(new LogicalMappingDef { Protocol = "ccp-read", Region = "PFLASH", LogicalStart = "0x80000000", FileOffset = "0", Length = "0x100000", Status = "INFERRED" });
        var mm = new MemoryManager(map);
        Assert.Null(mm.LogicalToOffset("ccp-read", "PFLASH", 0x80000010));
        map.LogicalMappings[0].Status = "VERIFIED";
        Assert.Equal(0x10, mm.LogicalToOffset("ccp-read", "PFLASH", 0x80000010));
        Assert.Single(mm.ValidateFile("PFLASH", new byte[100]));
    }
}

public class MemoryTests
{
    [Fact]
    public void HashesMatchKnownVectors()
    {
        Assert.Equal("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD", Hashing.Sha256("abc"u8));
        Assert.Equal(0xCBF43926u, Hashing.Crc32("123456789"u8));
    }

    [Fact]
    public void CompareMergesNearbyRanges()
    {
        var a = new byte[100]; var b = new byte[100];
        b[10] = 1; b[12] = 1; b[80] = 1;
        var r = BinaryCompare.Compare(a, b, mergeGap: 4);
        Assert.Equal(3, r.DifferentBytes);
        Assert.Equal(2, r.Ranges.Count);
        Assert.Equal(new DiffRange(10, 3), r.Ranges[0]);
    }

    [Fact]
    public void CoverageRunsAndBackupIntegrity()
    {
        var m = new MemoryImage("DFLASH", 0x100);
        m.Write(0, new byte[0x80], ByteSource.EcuRead);
        Assert.Equal(50.0, m.CoveragePercent(ByteSource.EcuRead));
        Assert.Equal(2, m.Runs().Count);
        var dir = Path.Combine(Path.GetTempPath(), "me17bk_" + Guid.NewGuid().ToString("N"));
        var bm = new BackupManager(dir);
        var e = bm.Save(m, "read", "SN1", "SW1");
        Assert.True(bm.VerifyIntegrity(e));
        File.WriteAllBytes(e.Path, new byte[0x100]);
        Assert.False(bm.VerifyIntegrity(bm.List().Single()));
    }
}

public class GateAndProgrammingTests
{
    [Fact]
    public void RealProfileKeepsMemoryOperationsLocked()
    {
        var c = new GateContext { Profile = TestKit.RealProfile(), Connected = true, KeyProvider = new SimulatorSeedKeyProvider(), BatteryVolts = 13 };
        var read = Gates.ReadMemory(c, "PFLASH");
        var write = Gates.WriteMemory(c, "PFLASH");
        Assert.False(read.Open);
        Assert.False(write.Open);
        Assert.Contains(read.Checks, x => x.Name.Contains("station address") && !x.Passed);
        Assert.Contains(write.Checks, x => x.Name == "Authorised key provider" && !x.Passed && x.Detail.Contains("simulator-only"));
        Assert.Contains(write.Checks, x => x.Name.Contains("Recovery") && !x.Passed);
    }

    [Fact]
    public void SimulatorWriteIsVerifiedByReadBack()
    {
        var cfg = TestKit.SmallSim();
        var p = TestKit.SimProfile(cfg);
        var (s, ecu, _) = TestKit.Connect(cfg, p);
        var keys = new SimulatorSeedKeyProvider();
        var reader = new CcpFlashReader(s, keys);
        var original = reader.Read("PFLASH", null, default);
        var bm = new BackupManager(Path.Combine(Path.GetTempPath(), "me17bk_" + Guid.NewGuid().ToString("N")));
        var backup = bm.Save(original, "read", "SIM", null);
        var file = MemoryImage.FromFile("PFLASH", original.Data.ToArray(), "mod");
        file.Data[0x123] ^= 0xFF; file.Data[0x3FF0] ^= 0x55;
        var ctx = new GateContext { Profile = p, Connected = true, Simulator = true, KeyProvider = keys, BatteryVolts = 12.9,
                                    FileToWrite = file, Backup = backup, BackupVerified = bm.VerifyIntegrity(backup) };
        var gate = Gates.WriteMemory(ctx, "PFLASH");
        Assert.True(gate.Open, gate.Summary);
        var rep = new KwpProgrammingEngine(s, keys, r => reader.Read(r, null, default)).Write(file, gate, null, default);
        Assert.True(rep.Success, rep.Message + "\n" + string.Join("\n", rep.Steps));
        Assert.True(rep.Verified);
        Assert.Equal(file.Data, ecu.Config.Pflash);
        s.Dispose();
    }

    [Fact]
    public void SeedsAndKeysNeverReachTheTraceOrReports()
    {
        var cfg = TestKit.SmallSim();
        cfg.CcpSeedKeyRequired = true;
        var p = TestKit.SimProfile(cfg);
        var log = new TraceLog();
        var (s, _, rec) = TestKit.Connect(cfg, p, log);
        s.Can.TraceFrames = true;
        var keys = new SimulatorSeedKeyProvider();
        new CcpFlashReader(s, keys).Read("PFLASH", null, default);   // CCP GET_SEED / UNLOCK
        s.Kwp!.Request(new byte[] { 0x10, 0x85 });
        var seed = s.Kwp.RequestPositive(new byte[] { 0x27, 0x01 });          // KWP seed
        var key = keys.ComputeKey("kwp", 1, seed[2..]);
        s.Kwp.Request(new byte[] { 0x27, 0x02 }.Concat(key).ToArray());
        s.Dispose();
        var text = string.Join("\n", log.Snapshot().Where(e => e.Channel != "CAN").Select(e => e.Text));
        Assert.Contains("security bytes hidden", text);
        Assert.Contains("seed hidden", text);
        Assert.Contains("key hidden", text);
        Assert.DoesNotContain(Hex.Format(seed[2..]), text);
        Assert.DoesNotContain(Hex.Format(key), text);
        var report = Me17.Core.Capture.CaptureReport.ToMarkdown(Me17.Core.Capture.CaptureAnalyzer.Analyze(TestKit.ToCapture(rec)), 400);
        Assert.DoesNotContain(Hex.Format(seed[2..]), report);
        Assert.DoesNotContain(Hex.Format(key), report);
    }

    [Fact]
    public void CcpSeedResourceMustBeVerifiedWhenAccessIsProtected()
    {
        var cfg = TestKit.SmallSim();
        cfg.CcpSeedKeyRequired = true;
        var p = TestKit.SimProfile(cfg);
        var ctx = new GateContext { Profile = p, Connected = true, Simulator = true, KeyProvider = new SimulatorSeedKeyProvider() };
        Assert.True(Gates.ReadMemory(ctx, "PFLASH").Open);
        p.Ccp.SeedResource = new EvidenceValue();   // unknown → never guessed
        var g = Gates.ReadMemory(ctx, "PFLASH");
        Assert.False(g.Open);
        Assert.Contains(g.Checks, c => c.Name == "CCP seed resource VERIFIED" && !c.Passed);
    }

    [Fact]
    public void ProgrammingFailure72IsReportedAsFailure()
    {
        var cfg = TestKit.SmallSim();
        cfg.FailProgrammingWith72 = true;
        var p = TestKit.SimProfile(cfg);
        var (s, _, _) = TestKit.Connect(cfg, p);
        var keys = new SimulatorSeedKeyProvider();
        var file = MemoryImage.FromFile("PFLASH", cfg.Pflash.ToArray(), "x");
        var gate = new GateResult("writeFlash", true, new());
        var rep = new KwpProgrammingEngine(s, keys, null).Write(file, gate, null, default);
        Assert.False(rep.Success);
        Assert.Contains(rep.Steps, x => x.Contains("0x72"));
        s.Dispose();
    }

    [Fact]
    public void SimulatorKeyRefusedOnRealHardware()
    {
        var cfg = TestKit.SmallSim();
        var p = TestKit.SimProfile(cfg);
        var ecu = new Me17.Core.Simulation.SimulatedEcu(cfg);
        var s = new EcuSession(new TraceLog(), p);
        s.Connect(ecu, false, isSimulator: false);
        var ex = Assert.Throws<OperationException>(() => new KwpProgrammingEngine(s, new SimulatorSeedKeyProvider(), null)
            .Write(MemoryImage.FromFile("PFLASH", cfg.Pflash, "x"), new GateResult("w", true, new()), null, default));
        Assert.Contains("simulator", ex.Message, StringComparison.OrdinalIgnoreCase);
        s.Dispose();
    }

    [Fact]
    public void PassiveModeNeverTransmits()
    {
        var cfg = TestKit.SmallSim();
        var ecu = new Me17.Core.Simulation.SimulatedEcu(cfg);
        var s = new EcuSession(new TraceLog(), TestKit.SimProfile(cfg));
        var info = s.Connect(ecu, passive: true, isSimulator: true);
        Assert.True(info.Passive);
        var ex = Assert.Throws<OperationException>(() => s.Can.Send(0x7E0, new byte[] { 0x01, 0x3E }));
        Assert.Equal("PASSIVE", ex.Code);
        Assert.Empty(ecu.TesterFrames);
        s.Dispose();
    }

    [Fact]
    public void AdapterLossIsDetected()
    {
        var cfg = TestKit.SmallSim();
        var (s, ecu, _) = TestKit.Connect(cfg);
        string? fault = null;
        s.Can.BusFault += (_, m) => fault = m;
        ecu.Config.UnplugAfterFrames = 1;
        Thread.Sleep(300);
        Assert.NotNull(fault);
        Assert.Contains("ADAPTER_LOST", fault);
        s.Dispose();
    }

    [Fact]
    public void BusOffBlocksTransmission()
    {
        var cfg = TestKit.SmallSim();
        var (s, ecu, _) = TestKit.Connect(cfg);
        ecu.Config.BusOffAfterFrames = 1;
        s.Kwp!.Request(new byte[] { 0x3E }, default, new Me17.Core.Protocols.DiagTiming { P2Ms = 50 }); // this frame triggers the simulated bus-off
        var deadline = DateTime.Now.AddSeconds(3);
        while (s.Can.LastBusState != BusState.BusOff && DateTime.Now < deadline) Thread.Sleep(20);
        Assert.Equal(BusState.BusOff, s.Can.LastBusState);
        Assert.Equal("BUS_OFF", Assert.Throws<OperationException>(() => s.Can.Send(0x7E0, new byte[] { 1, 0x3E })).Code);
        s.Dispose();
    }
}

public class AppControllerTests
{
    [Fact]
    public async Task SimulatorSessionThroughTheUiCommandApi()
    {
        var app = Path.Combine(Path.GetTempPath(), "me17app_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(app, "profiles", "Bosch_ME17.9.11.1"));
        File.Copy(Path.Combine(TestKit.RepoRoot, "ECU_PROFILE.json"), Path.Combine(app, "profiles", "Bosch_ME17.9.11.1", "ECU_PROFILE.json"));
        File.Copy(Path.Combine(TestKit.RepoRoot, "MEMORY_MAP.json"), Path.Combine(app, "profiles", "Bosch_ME17.9.11.1", "MEMORY_MAP.json"));
        using var c = new AppController(new AppPaths { AppDir = app, DataDir = Path.Combine(app, "data") });
        var events = new List<string>();
        c.Emit += e => { lock (events) events.Add(e); };

        var state = await c.HandleJsonAsync("""{"id":1,"cmd":"getState"}""");
        Assert.Contains("\"ok\":true", state);
        Assert.Contains("\"readFlash\":{\"enabled\":false", state);   // locked before connecting

        Assert.Contains("\"ok\":true", await c.HandleJsonAsync("""{"id":2,"cmd":"connect","args":{"deviceId":"sim"}}"""));
        var id = await c.HandleJsonAsync("""{"id":3,"cmd":"identify"}""");
        Assert.Contains("SIM-SN-000001", id);
        var dtc = await c.HandleJsonAsync("""{"id":4,"cmd":"readDtc"}""");
        Assert.Contains("P0300", dtc);
        var rd = await c.HandleJsonAsync("""{"id":5,"cmd":"readDflash"}""");
        Assert.Contains("\"ok\":true", rd);
        var hex = await c.HandleJsonAsync("""{"id":6,"cmd":"hexPage","args":{"offset":0,"rows":2}}""");
        Assert.Contains("\"rows\"", hex);
        var bad = await c.HandleJsonAsync("""{"id":7,"cmd":"writeFlash","args":{"confirm":"WRITE"}}""");
        Assert.Contains("\"ok\":false", bad);   // no PFLASH image / backup → refused
        await Task.Delay(250);
        lock (events) Assert.Contains(events, e => e.Contains("\"name\":\"log\""));
    }
}
