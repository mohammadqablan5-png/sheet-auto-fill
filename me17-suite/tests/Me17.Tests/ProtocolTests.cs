using Me17.Core.Can;
using Me17.Core.Engine;
using Me17.Core.IsoTp;
using Me17.Core.Protocols.Ccp;
using Me17.Core.Protocols.Kwp2000;
using Me17.Core.Protocols.Obd2;

namespace Me17.Tests;

public class IsoTpTests
{
    [Theory]
    [InlineData(0x00, 0)] [InlineData(0x0A, 10000)] [InlineData(0x7F, 127000)] [InlineData(0xF1, 100)] [InlineData(0xF9, 900)] [InlineData(0x80, 127000)]
    public void StMinConversion(byte st, int us) => Assert.Equal(us, IsoTpFrame.StMinToMicroseconds(st));

    [Fact]
    public void FrameTypes()
    {
        Assert.Equal(IsoTpFrameType.Single, IsoTpFrame.TypeOf(new byte[] { 0x02, 0x3E, 0x00 }));
        Assert.Equal(IsoTpFrameType.Invalid, IsoTpFrame.TypeOf(new byte[] { 0x05, 0x3E }));          // length beyond DLC
        Assert.Equal(IsoTpFrameType.First, IsoTpFrame.TypeOf(new byte[] { 0x10, 0x14, 1, 2, 3, 4, 5, 6 }));
        Assert.Equal(IsoTpFrameType.Consecutive, IsoTpFrame.TypeOf(new byte[] { 0x21, 1 }));
        Assert.Equal(IsoTpFrameType.FlowControl, IsoTpFrame.TypeOf(new byte[] { 0x30, 0, 0 }));
        Assert.Equal(IsoTpFrameType.Invalid, IsoTpFrame.TypeOf(new byte[] { 0xFF, 0, 0 }));
    }

    [Fact]
    public void ReassemblerRebuildsMultiFrameAndCountsPadding()
    {
        var r = new IsoTpReassembler();
        Assert.Null(r.Feed(new CanFrame(0x7E8, new byte[] { 0x10, 0x0A, 0x5A, 0x8C, 0x41, 0x42, 0x43, 0x44 }, 1)));
        Assert.Null(r.Feed(new CanFrame(0x7E0, new byte[] { 0x30, 0x00, 0x00, 0x55, 0x55, 0x55, 0x55, 0x55 }, 2)));
        var m = r.Feed(new CanFrame(0x7E8, new byte[] { 0x21, 0x45, 0x46, 0x47, 0x48, 0x55, 0x55, 0x55 }, 3));
        Assert.NotNull(m);
        Assert.Null(m!.Error);
        Assert.Equal("5A 8C 41 42 43 44 45 46 47 48", Hex.Format(m.Payload));
        Assert.Equal((byte)0x55, r.DominantPadding());
    }

    [Fact]
    public void ReassemblerReportsSequenceError()
    {
        var r = new IsoTpReassembler();
        r.Feed(new CanFrame(0x7E8, new byte[] { 0x10, 0x10, 1, 2, 3, 4, 5, 6 }, 1));
        var m = r.Feed(new CanFrame(0x7E8, new byte[] { 0x22, 7, 8, 9, 10, 11, 12, 13 }, 2));
        Assert.NotNull(m);
        Assert.Contains("Sequence error", m!.Error);
    }

    [Fact]
    public void LinkSendsAndReceivesMultiFrameThroughSimulator()
    {
        var cfg = TestKit.SmallSim();
        cfg.Identification[0x80] = Enumerable.Range(0, 60).Select(i => (byte)(0x30 + i % 10)).ToArray();
        var (s, _, _) = TestKit.Connect(cfg);
        var r = s.Kwp!.Request(new byte[] { 0x1A, 0x80 });
        Assert.True(r.Positive);
        Assert.Equal(62, r.Payload!.Length);
        s.Dispose();
    }
}

public class KwpTests
{
    [Fact]
    public void DtcParsingChecksCountAgainstLength()
    {
        var (n, list, issue) = Kwp.ParseDtcResponse(Hex.Parse("58 02 03 00 E0 01 71 60"));
        Assert.Equal(2, n); Assert.Equal(2, list.Count); Assert.Null(issue);
        (_, _, issue) = Kwp.ParseDtcResponse(Hex.Parse("58 03 03 00 E0 01 71 60"));
        Assert.Contains("declared 3", issue);
        (_, _, issue) = Kwp.ParseDtcResponse(Hex.Parse("58 01 03 00 E0 01"));
        Assert.Contains("not a multiple of 3", issue);
    }

    [Fact]
    public void NrcNames()
    {
        Assert.Equal("requiredTimeDelayNotExpired", Kwp.NrcName(0x37));
        Assert.Contains("generalProgrammingFailure", Kwp.NrcName(0x72));
        Assert.Equal("requestCorrectlyReceived-responsePending", Kwp.NrcName(0x78));
        Assert.Equal("ReadDTCByStatus", Kwp.ServiceName(0x18));
        Assert.Equal("ReadECUIdentification +RSP", Kwp.ServiceName(0x5A));
    }

    [Fact]
    public void ResponsePendingIsNotAFailure()
    {
        var cfg = TestKit.SmallSim(timeScale: 0.05); // clear takes 9.13 s * 0.05
        var (s, _, _) = TestKit.Connect(cfg);
        s.Kwp!.RequestPositive(Hex.Parse("10 90"));
        var r = s.Kwp.Request(Hex.Parse("14 FF 00"));
        Assert.True(r.Positive, r.ToString());
        Assert.True(r.PendingCount >= 1);
        Assert.Equal("54 FF 00", Hex.Format(r.Payload!));
        s.Dispose();
    }

    [Fact]
    public void TimeoutIsReportedNotThrown()
    {
        var cfg = TestKit.SmallSim();
        var (s, ecu, _) = TestKit.Connect(cfg);
        ecu.Config.Silent = true;
        var r = s.Kwp!.Request(new byte[] { 0x3E }, default, new Me17.Core.Protocols.DiagTiming { P2Ms = 100 });
        Assert.True(r.TimedOut);
        s.Dispose();
    }

    [Fact]
    public void ObdHelpers()
    {
        Assert.Equal("P0300", Obd2.DtcToText(0x0300));
        Assert.Equal("U0100", Obd2.DtcToText(0xC100));
        Assert.Equal(new[] { "5A3C9E01" }, Obd2.ParseCvn(Hex.Parse("49 06 01 5A 3C 9E 01")));
        Assert.Equal(new[] { "5A3C9E01" }, Obd2.ParseCvn(Hex.Parse("49 06 5A 3C 9E 01")));
    }
}

public class CcpTests
{
    [Fact]
    public void AddressByteOrders()
    {
        var b = new byte[4];
        Ccp.WriteU32(b, 0x80012345, ByteOrder.BigEndian);
        Assert.Equal("80 01 23 45", Hex.Format(b));
        Assert.Equal(0x80012345u, Ccp.ReadU32(b, ByteOrder.BigEndian));
        Ccp.WriteU32(b, 0x80012345, ByteOrder.LittleEndian);
        Assert.Equal("45 23 01 80", Hex.Format(b));
    }

    [Fact]
    public void DescribeCro() =>
        Assert.Equal("SET_MTA ctr=05 MTA0 ext 00 addr 0x80000000", Ccp.DescribeCro(Hex.Parse("02 05 00 00 80 00 00 00"), ByteOrder.BigEndian));

    [Fact]
    public void ReadMemoryMatchesSimulatorAndResyncsAfterLostReplies()
    {
        var cfg = TestKit.SmallSim();
        cfg.DropEveryNthCcpReply = 97;
        var (s, _, _) = TestKit.Connect(cfg);
        s.Ccp!.TimeoutMs = 30;
        s.Ccp.ConnectTo(0);
        var data = s.Ccp.ReadMemory(0x80000000, 4000, 0, null, default);
        Assert.Equal(cfg.Pflash.AsSpan(0, 4000).ToArray(), data);
        s.Dispose();
    }

    [Fact]
    public void WrongStationGetsNoAnswer()
    {
        var cfg = TestKit.SmallSim();
        var (s, _, _) = TestKit.Connect(cfg);
        s.Ccp!.TimeoutMs = 30; s.Ccp.Retries = 0;
        var ex = Assert.Throws<OperationException>(() => s.Ccp.ConnectTo(0x1234));
        Assert.Equal("CCP_TIMEOUT", ex.Code);
        s.Dispose();
    }

    [Fact]
    public void MemoryModifyingCommandsBlockedByDefault()
    {
        var cfg = TestKit.SmallSim();
        var (s, _, _) = TestKit.Connect(cfg);
        var ex = Assert.Throws<OperationException>(() => s.Ccp!.Command(Ccp.Dnload, new byte[] { 1, 0 }));
        Assert.Equal("WRITE_LOCKED", ex.Code);
        s.Dispose();
    }
}
