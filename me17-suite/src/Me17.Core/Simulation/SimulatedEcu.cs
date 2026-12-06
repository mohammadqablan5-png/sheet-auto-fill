using System.Collections.Concurrent;
using System.Diagnostics;
using Me17.Core.Can;
using Me17.Core.Capture;
using Me17.Core.Engine;
using Me17.Core.IsoTp;
using Me17.Core.Protocols.Ccp;

namespace Me17.Core.Simulation;

public sealed class SimulatorConfig
{
    public uint KwpRequestId { get; set; } = 0x7E0;
    public uint KwpResponseId { get; set; } = 0x7E8;
    public uint CcpCroId { get; set; } = 0x6A0;
    public uint CcpDtoId { get; set; } = 0x6A1;
    public byte? Padding { get; set; } = 0x00;
    /// <summary>1.0 = real time. Tests use small values so a 9 s clear runs in milliseconds.</summary>
    public double TimeScale { get; set; } = 1.0;
    public double ResponseDelayMs { get; set; } = 12;
    public double ClearDtcDurationMs { get; set; } = 9130;
    public double PendingIntervalMs { get; set; } = 2000;
    public Dictionary<byte, byte[]> Identification { get; set; } = new();
    public List<(ushort code, byte status)> Dtcs { get; set; } = new();
    public List<string> Cvns { get; set; } = new() { "5A3C9E01" };
    public string? Vin { get; set; } = "SIMULATED0000000X";
    public byte ClearSession { get; set; } = 0x90;

    // CCP
    public ushort StationAddress { get; set; } = 0x0000;
    public ByteOrder CcpOrder { get; set; } = ByteOrder.BigEndian;
    public uint PflashLogical { get; set; } = 0x80000000;
    public byte[] Pflash { get; set; } = Array.Empty<byte>();
    public uint DflashLogical { get; set; } = 0xAFE00000;
    public byte[] Dflash { get; set; } = Array.Empty<byte>();
    public bool CcpSeedKeyRequired { get; set; }

    // Programming model (simulator only; never derived from a real ECU)
    public bool ProgrammingModel { get; set; }
    public int MaxBlockLength { get; set; } = 0x80;
    public int SecurityAttemptsBeforeLockout { get; set; } = 3;
    public double SecurityLockoutMs { get; set; } = 10000;
    public bool FailProgrammingWith72 { get; set; }

    // fault injection
    public int DropEveryNthCcpReply { get; set; }
    public long BusOffAfterFrames { get; set; }
    public long UnplugAfterFrames { get; set; }
    public bool Silent { get; set; }

    /// <summary>Captured request → final positive response pairs replayed verbatim (capture-driven simulation).</summary>
    public Dictionary<string, byte[]> Replay { get; set; } = new();

    public static SimulatorConfig FromCapture(CaptureAnalysis a, SimulatorConfig? baseCfg = null)
    {
        var c = baseCfg ?? new SimulatorConfig();
        foreach (var t in a.Transactions.Where(t => t.Positive && t.Response != null && t.Request[0] is not (0x36 or 0x34 or 0x27 or 0x14)))
            c.Replay[Hex.Format(t.Request)] = t.Response!;
        if (a.IsoTpPadding is byte p) c.Padding = p;
        var kwp = a.Channels.FirstOrDefault(ch => ch.protocol == "KWP2000");
        if (kwp.tester != 0) { c.KwpRequestId = kwp.tester; c.KwpResponseId = kwp.ecu; }
        var ccp = a.Channels.FirstOrDefault(ch => ch.protocol == "CCP");
        if (ccp.tester != 0) { c.CcpCroId = ccp.tester; c.CcpDtoId = ccp.ecu; }
        if (a.CcpRead is { } r)
        {
            if (r.StationAddress is ushort st) c.StationAddress = st;
            c.CcpOrder = r.AddressOrder;
            if (r.Image != null && r.RegionName == "DFLASH") { c.Dflash = r.Image.Data; c.DflashLogical = r.BaseAddress; }
            else if (r.Image != null) { c.Pflash = r.Image.Data; c.PflashLogical = r.BaseAddress; }
        }
        var clear = a.Transactions.FirstOrDefault(t => t.Request[0] == 0x14 && t.Positive);
        if (clear?.TotalMs is double d) c.ClearDtcDurationMs = d;
        return c;
    }

    public static uint SimulatorKey(uint seed) => ((seed ^ 0x5A5A5A5Au) << 3) | ((seed ^ 0x5A5A5A5Au) >> 29);
}

/// <summary>
/// In-process ECU model implementing <see cref="ICanChannel"/>: KWP2000 over ISO-TP and a CCP slave, with
/// realistic pending responses (NRC 0x78) and timing. Used by the automated tests and by the UI demo mode.
/// </summary>
public sealed class SimulatedEcu : ICanChannel
{
    private readonly SimulatorConfig _c;
    private readonly BlockingCollection<CanFrame> _out = new();
    private readonly List<(double due, CanFrame f)> _scheduled = new();
    private readonly object _lock = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Thread? _timer;
    private volatile bool _open;
    private long _framesIn;
    private BusState _bus = BusState.Active;

    // ISO-TP server state
    private byte[]? _rxBuf; private int _rxGot; private byte _rxSn;
    private byte[]? _txPending; private int _txOff; private byte _txSn;

    // KWP state
    private byte _session = 0x81;
    private uint _seed;
    private int _badKeys;
    private double _lockedUntil;
    private bool _unlocked;
    private uint _dlAddr; private int _dlSize; private int _dlGot; private bool _dlActive;
    private bool _clearBusy;

    // CCP state
    private bool _ccpConnected;
    private uint _mta0;
    private int _ccpReplies;
    private uint _ccpSeed;
    private bool _ccpUnlocked;

    public SimulatedEcu(SimulatorConfig cfg) { _c = cfg; }

    public SimulatorConfig Config => _c;
    public string Name => "Simulator (ME17.9.11.1 model)";
    public bool IsOpen => _open;
    public bool ListenOnly { get; private set; }
    public int Bitrate { get; private set; }
    public List<CanFrame> TesterFrames { get; } = new();

    public void Open(int bitrate, bool listenOnly)
    {
        Bitrate = bitrate; ListenOnly = listenOnly; _open = true;
        _timer = new Thread(TimerLoop) { IsBackground = true, Name = "SimECU timer" };
        _timer.Start();
    }

    public void Close() { _open = false; _timer?.Join(500); }
    public void Dispose() => Close();

    public ChannelStatus GetStatus() => new(_open && !(_c.UnplugAfterFrames > 0 && _framesIn >= _c.UnplugAfterFrames), _bus,
        _bus == BusState.BusOff ? "simulated bus-off" : null);

    public double? ReadBatteryVoltage() => 12.9;

    public CanFrame? Receive(int timeoutMs)
    {
        if (_c.UnplugAfterFrames > 0 && _framesIn >= _c.UnplugAfterFrames) throw new IOException("Simulated adapter unplugged");
        return _out.TryTake(out var f, timeoutMs) ? f : null;
    }

    public void Send(CanFrame frame)
    {
        if (!_open) throw new InvalidOperationException("closed");
        _framesIn++;
        lock (TesterFrames) { if (TesterFrames.Count < 200000) TesterFrames.Add(frame); }
        if (_c.BusOffAfterFrames > 0 && _framesIn >= _c.BusOffAfterFrames) { _bus = BusState.BusOff; return; }
        if (_c.Silent) return;
        if (frame.Id == _c.KwpRequestId) OnIsoTpFrame(frame.Data);
        else if (frame.Id == _c.CcpCroId && frame.Data.Length == 8) OnCcp(frame.Data);
    }

    private double Now => _clock.Elapsed.TotalMilliseconds;

    private void Schedule(double delayMs, uint id, byte[] data)
    {
        // sub-millisecond replies (CCP DTOs, flow control) are delivered at once: the timer thread
        // only has ~1 ms resolution and would otherwise dominate the simulated transfer time
        if (delayMs * _c.TimeScale < 0.6) { lock (_lock) if (_scheduled.Count == 0) { _out.Add(new CanFrame(id, data, Now)); return; } }
        lock (_lock) _scheduled.Add((Now + delayMs * _c.TimeScale, new CanFrame(id, data)));
    }

    private void TimerLoop()
    {
        while (_open)
        {
            List<CanFrame>? due = null;
            lock (_lock)
            {
                if (_scheduled.Count > 0)
                {
                    double now = Now;
                    _scheduled.Sort((a, b) => a.due.CompareTo(b.due));
                    while (_scheduled.Count > 0 && _scheduled[0].due <= now) { (due ??= new()).Add(_scheduled[0].f); _scheduled.RemoveAt(0); }
                }
            }
            if (due != null) foreach (var f in due) _out.Add(f with { TimestampMs = Now });
            else Thread.Sleep(1);
        }
    }

    // ---------------- ISO-TP server ----------------
    private void OnIsoTpFrame(byte[] d)
    {
        switch (IsoTpFrame.TypeOf(d))
        {
            case IsoTpFrameType.Single:
                HandleKwp(d.AsSpan(1, d[0] & 0x0F).ToArray());
                break;
            case IsoTpFrameType.First:
                _rxBuf = new byte[((d[0] & 0x0F) << 8) | d[1]];
                _rxGot = Math.Min(6, _rxBuf.Length); Array.Copy(d, 2, _rxBuf, 0, _rxGot); _rxSn = 1;
                Schedule(0.5, _c.KwpResponseId, IsoTpFrame.Pad(new byte[] { 0x30, 0x00, 0x00 }, _c.Padding));
                break;
            case IsoTpFrameType.Consecutive:
                if (_rxBuf == null || (d[0] & 0x0F) != _rxSn) { _rxBuf = null; return; }
                int n = Math.Min(7, _rxBuf.Length - _rxGot);
                Array.Copy(d, 1, _rxBuf, _rxGot, n); _rxGot += n; _rxSn = (byte)((_rxSn + 1) & 0xF);
                if (_rxGot >= _rxBuf.Length) { var r = _rxBuf; _rxBuf = null; HandleKwp(r); }
                break;
            case IsoTpFrameType.FlowControl:
                if (_txPending == null) return;
                double t = 0.3;
                int st = IsoTpFrame.StMinToMicroseconds(d[2]);
                while (_txOff < _txPending.Length)
                {
                    int k = Math.Min(7, _txPending.Length - _txOff);
                    var cf = new byte[k + 1]; cf[0] = (byte)(0x20 | _txSn);
                    Array.Copy(_txPending, _txOff, cf, 1, k);
                    Schedule(t, _c.KwpResponseId, IsoTpFrame.Pad(cf, _c.Padding));
                    t += Math.Max(0.2, st / 1000.0);
                    _txOff += k; _txSn = (byte)((_txSn + 1) & 0xF);
                }
                _txPending = null;
                break;
        }
    }

    private void Reply(double delay, byte[] payload)
    {
        if (payload.Length <= 7)
        {
            var sf = new byte[payload.Length + 1]; sf[0] = (byte)payload.Length; payload.CopyTo(sf, 1);
            Schedule(delay, _c.KwpResponseId, IsoTpFrame.Pad(sf, _c.Padding));
            return;
        }
        var ff = new byte[8]; ff[0] = (byte)(0x10 | payload.Length >> 8); ff[1] = (byte)payload.Length;
        Array.Copy(payload, 0, ff, 2, 6);
        _txPending = payload; _txOff = 6; _txSn = 1;
        Schedule(delay, _c.KwpResponseId, ff);
    }

    private void Neg(byte sid, byte nrc, double delay = -1) => Reply(delay < 0 ? _c.ResponseDelayMs : delay, new byte[] { 0x7F, sid, nrc });

    // ---------------- KWP2000 model ----------------
    private void HandleKwp(byte[] r)
    {
        double dly = _c.ResponseDelayMs;
        if (r.Length == 0) return;
        if (_c.Replay.TryGetValue(Hex.Format(r), out var rec) && r[0] != 0x18) { Reply(dly, rec); return; }
        byte sid = r[0];
        switch (sid)
        {
            case 0x3E: Reply(dly, new byte[] { 0x7E }.Concat(r.Skip(1)).ToArray()); return;
            case 0x1A:
                if (r.Length < 2) { Neg(sid, 0x12); return; }
                if (_c.Identification.TryGetValue(r[1], out var id)) Reply(dly, new byte[] { 0x5A, r[1] }.Concat(id).ToArray());
                else Neg(sid, 0x12);
                return;
            case 0x18:
                if (r.Length != 4) { Neg(sid, 0x12); return; }
                var dtcRsp = new List<byte> { 0x58, (byte)_c.Dtcs.Count };
                foreach (var (code, st) in _c.Dtcs) { dtcRsp.Add((byte)(code >> 8)); dtcRsp.Add((byte)code); dtcRsp.Add(st); }
                Reply(dly, dtcRsp.ToArray());
                return;
            case 0x10:
                if (r.Length < 2) { Neg(sid, 0x12); return; }
                if (r[1] == 0x81 || r[1] == _c.ClearSession || (_c.ProgrammingModel && r[1] == 0x85))
                { _session = r[1]; _unlocked = false; Reply(dly, new byte[] { 0x50, r[1] }); }
                else Neg(sid, 0x12);
                return;
            case 0x14:
                if (_clearBusy) { Neg(sid, 0x21); return; }
                _clearBusy = true;
                double total = _c.ClearDtcDurationMs;
                for (double t = 25; t < total - 1; t += _c.PendingIntervalMs) Neg(sid, 0x78, t);
                Reply(total, new byte[] { 0x54 }.Concat(r.Skip(1)).ToArray());
                _c.Dtcs.Clear();
                Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, total * _c.TimeScale))).ContinueWith(_ => _clearBusy = false);
                return;
            case 0x09:
                if (r.Length >= 2 && r[1] == 0x06)
                {
                    var cv = new List<byte> { 0x49, 0x06, (byte)_c.Cvns.Count };
                    foreach (var c in _c.Cvns) cv.AddRange(Convert.FromHexString(c));
                    Reply(dly, cv.ToArray());
                }
                else if (r.Length >= 2 && r[1] == 0x02 && _c.Vin != null)
                    Reply(dly, new byte[] { 0x49, 0x02, 0x01 }.Concat(System.Text.Encoding.ASCII.GetBytes(_c.Vin)).ToArray());
                else Neg(sid, 0x12);
                return;
        }
        if (!_c.ProgrammingModel) { Neg(sid, 0x11); return; }
        HandleProgramming(r);
    }

    private void HandleProgramming(byte[] r)
    {
        double dly = _c.ResponseDelayMs;
        byte sid = r[0];
        bool prog = _session == 0x85;
        switch (sid)
        {
            case 0x27:
                if (!prog) { Neg(sid, 0x22); return; }
                if (r.Length >= 2 && r[1] == 0x01)
                {
                    if (Now < _lockedUntil) { Neg(sid, 0x37); return; }
                    _seed = (uint)Random.Shared.Next(1, int.MaxValue);
                    Reply(dly, new byte[] { 0x67, 0x01, (byte)(_seed >> 24), (byte)(_seed >> 16), (byte)(_seed >> 8), (byte)_seed });
                }
                else if (r.Length == 6 && r[1] == 0x02)
                {
                    uint key = (uint)(r[2] << 24 | r[3] << 16 | r[4] << 8 | r[5]);
                    if (key == SimulatorConfig.SimulatorKey(_seed)) { _unlocked = true; _badKeys = 0; Reply(dly, new byte[] { 0x67, 0x02, 0x34 }); }
                    else if (++_badKeys >= _c.SecurityAttemptsBeforeLockout) { _lockedUntil = Now + _c.SecurityLockoutMs * _c.TimeScale; Neg(sid, 0x36); }
                    else Neg(sid, 0x35);
                }
                else Neg(sid, 0x12);
                return;
            case 0x31:
                if (!_unlocked) { Neg(sid, 0x33); return; }
                if (r.Length >= 2 && r[1] == 0xFF) // simulator erase routine
                {
                    for (double t = 25; t < 3000; t += 1000) Neg(sid, 0x78, t);
                    Array.Fill(_c.Pflash, (byte)0xFF);
                    Reply(3000, new byte[] { 0x71, r[1] });
                }
                else Reply(dly, new byte[] { 0x71, r.Length > 1 ? r[1] : (byte)0 });
                return;
            case 0x34:
                if (!_unlocked) { Neg(sid, 0x33); return; }
                if (r.Length != 8) { Neg(sid, 0x12); return; }
                _dlAddr = (uint)(r[1] << 16 | r[2] << 8 | r[3]);
                _dlSize = r[5] << 16 | r[6] << 8 | r[7];
                if (_dlAddr + _dlSize > _c.Pflash.Length) { Neg(sid, 0x42); return; }
                _dlGot = 0; _dlActive = true;
                Reply(dly, new byte[] { 0x74, (byte)_c.MaxBlockLength });
                return;
            case 0x36:
                if (!_dlActive) { Neg(sid, 0x22); return; }
                if (_c.FailProgrammingWith72 && _dlGot > _dlSize / 2) { _dlActive = false; Neg(sid, 0x72, 200); return; }
                int n = r.Length - 1;
                if (n > _c.MaxBlockLength - 1 || _dlGot + n > _dlSize) { Neg(sid, 0x75); return; }
                Array.Copy(r, 1, _c.Pflash, _dlAddr + _dlGot, n);
                _dlGot += n;
                Reply(2, new byte[] { 0x76 });
                return;
            case 0x37:
                if (!_dlActive || _dlGot != _dlSize) { Neg(sid, 0x22); return; }
                _dlActive = false;
                Reply(dly, new byte[] { 0x77 });
                return;
            case 0x11:
                _session = 0x81; _unlocked = false; _ccpConnected = false;
                Reply(dly, new byte[] { 0x51, r.Length > 1 ? r[1] : (byte)1 });
                return;
        }
        Neg(sid, 0x11);
    }

    // ---------------- CCP slave model ----------------
    private void OnCcp(byte[] cro)
    {
        byte cmd = cro[0], ctr = cro[1];
        void Ack(byte err, params byte[] data)
        {
            if (_c.DropEveryNthCcpReply > 0 && ++_ccpReplies % _c.DropEveryNthCcpReply == 0) return;
            var d = new byte[8]; d[0] = 0xFF; d[1] = err; d[2] = ctr;
            Array.Copy(data, 0, d, 3, Math.Min(5, data.Length));
            Schedule(0.25, _c.CcpDtoId, d);
        }
        if (cmd == Ccp.Connect)
        {
            ushort st = (ushort)(cro[2] | cro[3] << 8);
            if (st != _c.StationAddress) return; // other station: stay silent (CCP 2.1)
            _ccpConnected = true; Ack(0); return;
        }
        if (!_ccpConnected) return;
        switch (cmd)
        {
            case Ccp.GetCcpVersion: Ack(0, 2, 1); return;
            case Ccp.ExchangeId: Ack(0, 4, 0, 0x03, (byte)(_c.CcpSeedKeyRequired ? 0x03 : 0x00)); return;
            case Ccp.GetSeed:
                _ccpSeed = (uint)Random.Shared.Next(1, int.MaxValue);
                Ack(0, (byte)(_c.CcpSeedKeyRequired ? 1 : 0), (byte)(_ccpSeed >> 24), (byte)(_ccpSeed >> 16), (byte)(_ccpSeed >> 8), (byte)_ccpSeed);
                return;
            case Ccp.Unlock:
            {
                uint k = (uint)(cro[2] << 24 | cro[3] << 16 | cro[4] << 8 | cro[5]);
                if (k == SimulatorConfig.SimulatorKey(_ccpSeed)) { _ccpUnlocked = true; Ack(0, 0x03); } else Ack(0x35);
                return;
            }
            case Ccp.SetMta:
                if (cro[2] == 0) _mta0 = Ccp.ReadU32(cro.AsSpan(4, 4), _c.CcpOrder);
                Ack(0); return;
            case Ccp.Upload:
            case Ccp.ShortUp:
            {
                if (_c.CcpSeedKeyRequired && !_ccpUnlocked) { Ack(0x33); return; }
                int n = cro[2];
                uint addr = cmd == Ccp.ShortUp ? Ccp.ReadU32(cro.AsSpan(4, 4), _c.CcpOrder) : _mta0;
                if (n is < 1 or > 5) { Ack(0x32); return; }
                var data = ReadMem(addr, n);
                if (data == null) { Ack(0x32); return; }
                if (cmd == Ccp.Upload) _mta0 += (uint)n;
                Ack(0, data);
                return;
            }
            case Ccp.Disconnect:
                if (cro[2] == 1) { _ccpConnected = false; _ccpUnlocked = false; }
                Ack(0); return;
            default:
                Ack(0x30); return;
        }
    }

    private byte[]? ReadMem(uint addr, int n)
    {
        if (addr >= _c.PflashLogical && addr + n <= _c.PflashLogical + (uint)_c.Pflash.Length)
            return _c.Pflash.AsSpan((int)(addr - _c.PflashLogical), n).ToArray();
        if (addr >= _c.DflashLogical && addr + n <= _c.DflashLogical + (uint)_c.Dflash.Length)
            return _c.Dflash.AsSpan((int)(addr - _c.DflashLogical), n).ToArray();
        return null;
    }
}
