using Me17.Core.Can;
using Me17.Core.IsoTp;
using Me17.Core.Profiles;
using Me17.Core.Protocols;
using Me17.Core.Protocols.Ccp;
using Me17.Core.Protocols.Kwp2000;

namespace Me17.Core.Engine;

public sealed record ConnectionInfo(bool AdapterOpen, bool EcuResponding, double? ResponseMs, double? BatteryVolts, bool Passive, string Message);

/// <summary>Binds a channel, the protocol engines and an ECU profile together.</summary>
public sealed class EcuSession : IDisposable
{
    public TraceLog Log { get; }
    public EcuProfile Profile { get; }
    public CanEngine Can { get; }
    public IsoTpLink? KwpLink { get; private set; }
    public Kwp2000Client? Kwp { get; private set; }
    public CcpClient? Ccp { get; private set; }
    public ConnectionInfo? Connection { get; private set; }
    public bool IsSimulator { get; private set; }
    public string ActiveProtocol { get; set; } = "—";

    public EcuSession(TraceLog log, EcuProfile profile)
    {
        Log = log; Profile = profile; Can = new CanEngine(log);
    }

    public ConnectionInfo Connect(ICanChannel channel, bool passive, bool isSimulator, CancellationToken ct = default)
    {
        IsSimulator = isSimulator;
        Can.Attach(channel, Profile.Bitrate, passive);
        var k = Profile.Kwp2000;
        var pad = k.IsoTp.Padding.AsLong();
        KwpLink = new IsoTpLink(Can, Log, ProfileNumbers.ParseId(k.Channel.TxId), ProfileNumbers.ParseId(k.Channel.RxId), new IsoTpOptions
        {
            Padding = pad is long p ? (byte)p : null,
            BlockSize = (byte)k.IsoTp.BlockSize,
            StMin = (byte)k.IsoTp.StMin,
        });
        Kwp = new Kwp2000Client(KwpLink, Log, new DiagTiming { P2Ms = k.Timing.P2Ms, P2ExtendedMs = k.Timing.P2ExtendedMs, MaxTotalMs = k.Timing.MaxTotalMs });
        var c = Profile.Ccp;
        if (!string.IsNullOrEmpty(c.Channel.TxId))
        {
            var order = string.Equals(c.AddressByteOrder.AsString(), "LittleEndian", StringComparison.OrdinalIgnoreCase) ? ByteOrder.LittleEndian : ByteOrder.BigEndian;
            Ccp = new CcpClient(Can, Log, ProfileNumbers.ParseId(c.Channel.TxId), ProfileNumbers.ParseId(c.Channel.RxId), order) { TimeoutMs = c.TimeoutMs };
        }
        double? vb = null;
        try { vb = channel.ReadBatteryVoltage(); } catch { }

        if (passive)
        {
            Connection = new ConnectionInfo(true, false, null, vb, true, "Passive monitoring: listening only, nothing is transmitted.");
            ActiveProtocol = "Monitor";
            return Connection;
        }
        // Probe with the tester-present request recorded in the profile (3E)
        var tp = Hex.Parse(k.TesterPresent.Request.Length > 0 ? k.TesterPresent.Request : "3E");
        DiagResponse r = Kwp.Request(tp, ct, new DiagTiming { P2Ms = Math.Max(300, k.Timing.P2Ms), P2ExtendedMs = 2000, MaxTotalMs = 3000 });
        if (r.TimedOut) r = Kwp.Request(tp, ct);
        ActiveProtocol = "KWP2000";
        Connection = r.TimedOut
            ? new ConnectionInfo(true, false, null, vb, false, "Adapter open, but the ECU does not answer Tester Present (check ignition, wiring, bitrate).")
            : new ConnectionInfo(true, true, r.ElapsedMs, vb, false, r.Positive ? "ECU responding (KWP2000)" : $"ECU answered with NRC 0x{r.Nrc:X2} {r.NrcText}");
        return Connection;
    }

    public void Disconnect()
    {
        Can.Detach();
        Connection = null;
        KwpLink = null; Kwp = null; Ccp = null;
        ActiveProtocol = "—";
    }

    public void Dispose() => Disconnect();

    public Kwp2000Client RequireKwp() => Kwp ?? throw new OperationException("NOT_CONNECTED", "Not connected.");
}
