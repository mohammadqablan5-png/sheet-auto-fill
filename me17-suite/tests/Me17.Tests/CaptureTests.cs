using Me17.Core.Capture;
using Me17.Core.Diagnostics;
using Me17.Core.Engine;
using Me17.Core.Evidence;
using Me17.Core.Programming;
using Me17.Core.Protocols.Ccp;

namespace Me17.Tests;

public class CaptureParserTests
{
    [Fact]
    public void ParsesTrcV11()
    {
        var c = CaptureParser.Parse("x.trc", new[]
        {
            ";$FILEVERSION=1.1", ";   Bit rate: 500 kbit/s",
            "     1)      1059.6  Rx         07E0  8  02 3E 00 00 00 00 00 00",
            "     2)      1061.2  Rx         07E8  2  01 7E",
        });
        Assert.Equal(2, c.Frames.Count);
        Assert.Equal(0x7E0u, c.Frames[0].Id);
        Assert.Equal(1.6, c.Frames[1].TimestampMs, 3);
        Assert.Equal(500000, c.HeaderBitrate);
    }

    [Fact]
    public void ParsesTrcV2()
    {
        var c = CaptureParser.Parse("x.trc", new[]
        {
            ";$FILEVERSION=2.0", ";$STARTTIME=44000.5",
            "      1      1059.600 DT     07E0 Rx 8  02 3E 00 00 00 00 00 00",
            "      2      1060.100 DT     06A0 Rx 8  01 01 00 00 00 00 00 00",
            "      3      1060.300 ER     06A0 Rx 8  00 00 00 00 00 00 00 00",
        });
        Assert.Equal(2, c.Frames.Count);
        Assert.Equal(1, c.ErrorFrames);
        Assert.Equal("PCAN trc v2.0", c.Format);
    }

    [Fact]
    public void ParsesCsvWithSecondsAndPackedData()
    {
        var c = CaptureParser.Parse("x.csv", new[]
        {
            "Time,ID,DLC,Data",
            "0.000100,7E0,8,023E000000000000",
            "0.000400,7E8,2,017E",
            "0.001000,6A0,8,0101000000000000",
        });
        Assert.Equal(3, c.Frames.Count);
        Assert.Equal("s", c.TimestampUnit);
        Assert.Equal(0.3, c.Frames[1].TimestampMs, 3);
        Assert.Equal("01 7E", Hex.Format(c.Frames[1].Data));
    }

    [Fact]
    public void ParsesMicrosecondCsvAndKeepsUnparsedLines()
    {
        var c = CaptureParser.Parse("x.csv", new[]
        {
            "Timestamp (us);Id;Len;D0;D1;D2",
            "1000;0x7E0;3;02;10;90",
            "garbage line that is not a frame",
            "1550;0x7E8;3;02;50;90",
        });
        Assert.Equal(2, c.Frames.Count);
        Assert.Equal("us", c.TimestampUnit);
        Assert.Equal(0.55, c.Frames[1].TimestampMs, 3);
        Assert.Equal(1, c.UnparsedCount);
    }
}

public class CaptureAnalyzerTests
{
    [Fact]
    public void IdentificationAndDtcCaptureIsReanalysedFromRawFrames()
    {
        var cfg = TestKit.SmallSim();
        var (s, _, rec) = TestKit.Connect(cfg);
        var d = new DiagnosticEngine(s, DtcDictionary.Load(null));
        d.Identify(); d.ReadDtc();
        s.Dispose();
        var a = CaptureAnalyzer.Analyze(TestKit.ToCapture(rec));
        Assert.Contains(a.Channels, c => c.protocol == "KWP2000" && c.tester == 0x7E0 && c.ecu == 0x7E8);
        Assert.Contains(a.Transactions, t => Hex.Format(t.Request) == "1A 8C" && t.Positive);
        Assert.Contains(a.Transactions, t => Hex.Format(t.Request) == "09 06" && t.Protocol == "OBD-II");
        Assert.Contains("1A 8C", a.ObservedIdentity.Keys);
        Assert.Contains(a.DtcObservations, o => o.Contains("P0300"));
        Assert.Contains(a.Findings, f => f.Key == "channel.kwp2000" && f.Status == EvidenceStatus.Verified);
        Assert.Contains(a.Phases, p => p.Name == "Identification");
    }

    [Fact]
    public void ClearDtcPendingSequenceAndDurationAreMeasured()
    {
        var cfg = TestKit.SmallSim(timeScale: 0.05);
        var (s, _, rec) = TestKit.Connect(cfg);
        var r = new DiagnosticEngine(s, DtcDictionary.Load(null)).ClearDtc();
        s.Dispose();
        Assert.True(r.Success, r.Message);
        Assert.Empty(r.After!.Dtcs);
        var a = CaptureAnalyzer.Analyze(TestKit.ToCapture(rec));
        var clear = a.Transactions.Single(t => t.Request[0] == 0x14);
        Assert.True(clear.Positive);
        Assert.True(clear.PendingCount >= 1);
        Assert.InRange(clear.TotalMs!.Value, 9130 * 0.05 * 0.8, 9130 * 0.05 * 2.5);
        Assert.Contains(a.NrcEvents, n => n.Nrc == 0x78);
        Assert.Contains(a.Phases, p => p.Name == "Clear DTC");
    }

    [Theory]
    [InlineData(ByteOrder.BigEndian)]
    [InlineData(ByteOrder.LittleEndian)]
    public void CcpReadIsReconstructedWithCoverageAndReferenceCheck(ByteOrder order)
    {
        var cfg = TestKit.SmallSim();
        cfg.CcpOrder = order;
        cfg.DropEveryNthCcpReply = 211;
        var p = TestKit.SimProfile(cfg);
        p.Ccp.AddressByteOrder = Me17.Core.Profiles.EvidenceValue.Of(order.ToString(), EvidenceStatus.Verified, "test");
        var (s, _, rec) = TestKit.Connect(cfg, p);
        s.Ccp!.TimeoutMs = 30;
        new CcpFlashReader(s, null).Read("PFLASH", null, default);
        s.Dispose();
        var a = CaptureAnalyzer.Analyze(TestKit.ToCapture(rec), cfg.Pflash, cfg.Pflash.Length);
        var r = a.CcpRead!;
        Assert.Equal(order, r.AddressOrder);
        Assert.Equal(0x80000000u, r.BaseAddress);
        Assert.Equal(100.0, r.CoveragePercent, 3);
        Assert.Equal(0, r.ConflictingBytes);
        Assert.True(r.LostReplies > 0);           // injected drops were seen…
        Assert.Equal(0, r.ReferenceMismatches);   // …and still every byte matches the reference
        Assert.Equal(cfg.Pflash, r.Image!.Data);
        Assert.Contains(a.Findings, f => f.Key == "channel.ccp" && f.Value.Contains("0x6A0"));
        Assert.Contains(a.Switches, sw => sw.To == "CCP");
    }

    [Fact]
    public void PartialReadIsCompletedOnlyFromReferenceAndMarked()
    {
        var cfg = TestKit.SmallSim();
        var (s, _, rec) = TestKit.Connect(cfg);
        s.Ccp!.ConnectTo(0);
        s.Ccp.ReadMemory(0x80000000, 0x1000, 0, null, default);
        s.Dispose();
        var a = CaptureAnalyzer.Analyze(TestKit.ToCapture(rec), null, cfg.Pflash.Length);
        var img = a.CcpRead!.Image!;
        Assert.Equal(25.0, a.CcpRead.CoveragePercent, 2);
        Assert.Single(a.CcpRead.MissingRanges);
        int filled = img.CompleteFromReference(cfg.Pflash);
        Assert.Equal(cfg.Pflash.Length - 0x1000, filled);
        Assert.Equal(cfg.Pflash, img.Data);
        Assert.Equal(0x1000, img.Count(Me17.Core.Memory.ByteSource.Capture));
    }

    [Fact]
    public void DflashReadIsMatchedToDflashBySizeNotScoredAgainstPflash()
    {
        var cfg = TestKit.SmallSim(pflash: 0x100000);
        cfg.Dflash = Me17.Services.SimulatorProfile.Synthetic(0x4000, 11);
        var (s, _, rec) = TestKit.Connect(cfg);
        s.Ccp!.ConnectTo(0);
        s.Ccp.ReadMemory(cfg.DflashLogical, 0x4000, 0, null, default);
        s.Dispose();
        var a = CaptureAnalyzer.Analyze(TestKit.ToCapture(rec), null, 0x100000, 0x4000);
        Assert.Equal("DFLASH", a.CcpRead!.RegionName);
        Assert.Equal(100.0, a.CcpRead.CoveragePercent, 3);
        Assert.Equal(cfg.Dflash, a.CcpRead.Image!.Data);
        // the region choice is a size match, so it must never be reported as VERIFIED
        Assert.Contains(a.Findings, f => f.Key == "ccp.readRegion" && f.Status == EvidenceStatus.Inferred);
        Assert.Contains(a.Findings, f => f.Key == "ccp.readCoverage" && f.Status == EvidenceStatus.Inferred);
    }

    [Fact]
    public void ProgrammingFlowIsAnalysedIncludingNrc37()
    {
        var cfg = TestKit.SmallSim();
        cfg.SecurityAttemptsBeforeLockout = 1;
        var (s, _, rec) = TestKit.Connect(cfg);
        var k = s.Kwp!;
        k.RequestPositive(Hex.Parse("10 85"));
        k.RequestPositive(Hex.Parse("27 01"));
        Assert.Equal((byte?)0x36, k.Request(Hex.Parse("27 02 00 00 00 00")).Nrc);   // wrong key → lockout
        Assert.Equal((byte?)0x37, k.Request(Hex.Parse("27 01")).Nrc);               // required time delay
        Thread.Sleep((int)(cfg.SecurityLockoutMs * cfg.TimeScale) + 30);
        var seed = k.RequestPositive(Hex.Parse("27 01"))[2..];
        k.RequestPositive(Hex.Parse("27 02 " + Hex.Format(new SimulatorSeedKeyProvider().ComputeKey("kwp", 1, seed))));
        k.RequestPositive(Hex.Parse("34 00 00 00 00 00 01 00"));
        for (int i = 0; i < 0x100; i += 0x40) k.RequestPositive(new byte[] { 0x36 }.Concat(cfg.Pflash.Skip(i).Take(0x40)).ToArray());
        k.RequestPositive(new byte[] { 0x37 });
        s.Dispose();
        var a = CaptureAnalyzer.Analyze(TestKit.ToCapture(rec), cfg.Pflash);
        var p = a.Programming!;
        var seg = Assert.Single(p.Segments);
        Assert.Equal(0x100u, seg.Size);
        Assert.Equal(0x100, seg.Data.Count);
        Assert.True(seg.ExitPositive);
        Assert.Equal(0L, seg.ReferenceOffset);
        Assert.NotNull(p.Nrc37RetryDelayMs);
        Assert.Contains(p.Problems, x => x.Contains("0x37"));
        Assert.Contains(a.Findings, f => f.Key == "programming.securityAccess");
    }

    [Fact]
    public void EvidenceAccumulatesAndFlagsConflicts()
    {
        var store = new EvidenceStore();
        var cap = CaptureParser.Parse("a.trc", new[] { "1) 1.0 Rx 07E0 8 02 3E 00 00 00 00 00 00", "2) 2.0 Rx 07E8 8 01 7E 00 00 00 00 00 00" });
        store.Merge(CaptureAnalyzer.Analyze(cap));
        var cap2 = CaptureParser.Parse("b.trc", new[] { "1) 1.0 Rx 07E0 8 02 3E AA AA AA AA AA AA", "2) 2.0 Rx 07E8 8 01 7E AA AA AA AA AA AA" });
        store.Merge(CaptureAnalyzer.Analyze(cap2));
        Assert.Equal(2, store.ImportedCaptures.Count);
        Assert.True(store.Entries["isotp.padding"].Conflict);
        Assert.False(store.IsVerified("isotp.padding"));
        Assert.True(store.IsVerified("channel.kwp2000"));
    }
}
