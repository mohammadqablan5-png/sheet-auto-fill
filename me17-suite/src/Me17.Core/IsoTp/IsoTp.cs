using System.Diagnostics;
using Me17.Core.Can;
using Me17.Core.Engine;

namespace Me17.Core.IsoTp;

public sealed record IsoTpOptions
{
    /// <summary>Pad byte for short frames; null sends the minimal DLC. Taken from the ECU profile (capture evidence).</summary>
    public byte? Padding { get; init; } = 0x00;
    public byte BlockSize { get; init; } = 0;          // we ask the ECU for: 0 = no further FC
    public byte StMin { get; init; } = 0;              // we ask the ECU for (raw STmin byte)
    public int NBsTimeoutMs { get; init; } = 1000;      // wait for FC after FF / block
    public int NCrTimeoutMs { get; init; } = 1000;      // wait for next CF
    public int MinTxSeparationUs { get; init; } = 0;    // extra spacing we always add between our CFs
}

public enum IsoTpFrameType { Single = 0, First = 1, Consecutive = 2, FlowControl = 3, Invalid = 0xF }

public static class IsoTpFrame
{
    public static IsoTpFrameType TypeOf(ReadOnlySpan<byte> data) =>
        data.Length == 0 ? IsoTpFrameType.Invalid : (data[0] >> 4) switch
        {
            0 => (data[0] & 0x0F) is >= 1 and <= 7 && (data[0] & 0x0F) <= data.Length - 1 ? IsoTpFrameType.Single : IsoTpFrameType.Invalid,
            1 => data.Length == 8 ? IsoTpFrameType.First : IsoTpFrameType.Invalid,
            2 => IsoTpFrameType.Consecutive,
            3 => (data[0] & 0x0F) <= 2 && data.Length >= 3 ? IsoTpFrameType.FlowControl : IsoTpFrameType.Invalid,
            _ => IsoTpFrameType.Invalid,
        };

    /// <summary>STmin byte to microseconds (ISO 15765-2).</summary>
    public static int StMinToMicroseconds(byte st) => st switch
    {
        <= 0x7F => st * 1000,
        >= 0xF1 and <= 0xF9 => (st - 0xF0) * 100,
        _ => 127000, // reserved values -> treat as max
    };

    public static byte[] Pad(byte[] data, byte? pad)
    {
        if (pad == null || data.Length >= 8) return data;
        var r = new byte[8];
        Array.Fill(r, pad.Value);
        Array.Copy(data, r, data.Length);
        return r;
    }
}

/// <summary>Active ISO 15765-2 link (normal 11-bit addressing) on top of <see cref="CanEngine"/>.</summary>
public sealed class IsoTpLink
{
    private readonly CanEngine _can;
    private readonly TraceLog _log;
    public uint TxId { get; }
    public uint RxId { get; }
    public IsoTpOptions Options { get; set; }

    public IsoTpLink(CanEngine can, TraceLog log, uint txId, uint rxId, IsoTpOptions? options = null)
    {
        _can = can; _log = log; TxId = txId; RxId = rxId; Options = options ?? new IsoTpOptions();
        _can.Subscribe(rxId);
    }

    public void FlushRx() => _can.Flush(RxId);

    public void Send(byte[] payload, CancellationToken ct = default)
    {
        if (payload.Length == 0 || payload.Length > 4095) throw new ArgumentException("ISO-TP payload must be 1..4095 bytes");
        if (payload.Length <= 7)
        {
            var sf = new byte[payload.Length + 1];
            sf[0] = (byte)payload.Length;
            payload.CopyTo(sf, 1);
            _can.Send(TxId, IsoTpFrame.Pad(sf, Options.Padding));
            return;
        }
        var ff = new byte[8];
        ff[0] = (byte)(0x10 | (payload.Length >> 8));
        ff[1] = (byte)(payload.Length & 0xFF);
        Array.Copy(payload, 0, ff, 2, 6);
        _can.Send(TxId, ff);
        int offset = 6;
        byte sn = 1;
        while (offset < payload.Length)
        {
            var (bs, stUs) = WaitFlowControl(ct);
            int sentInBlock = 0;
            var sw = Stopwatch.StartNew();
            while (offset < payload.Length && (bs == 0 || sentInBlock < bs))
            {
                ct.ThrowIfCancellationRequested();
                int n = Math.Min(7, payload.Length - offset);
                var cf = new byte[n + 1];
                cf[0] = (byte)(0x20 | sn);
                Array.Copy(payload, offset, cf, 1, n);
                int waitUs = Math.Max(stUs, Options.MinTxSeparationUs);
                if (waitUs > 0) SpinWaitMicroseconds(sw, waitUs);
                _can.Send(TxId, IsoTpFrame.Pad(cf, Options.Padding));
                sw.Restart();
                offset += n; sn = (byte)((sn + 1) & 0x0F); sentInBlock++;
            }
        }
    }

    private (int bs, int stUs) WaitFlowControl(CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds < Options.NBsTimeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            var f = _can.Receive(RxId, 50);
            if (f == null) continue;
            if (IsoTpFrame.TypeOf(f.Data) != IsoTpFrameType.FlowControl) continue;
            int fs = f.Data[0] & 0x0F;
            if (fs == 0) return (f.Data[1], IsoTpFrame.StMinToMicroseconds(f.Data[2]));
            if (fs == 1) { deadline.Restart(); continue; } // WAIT
            throw new OperationException("ISOTP_OVERFLOW", "ECU rejected the multi-frame message (flow control OVERFLOW).");
        }
        throw new OperationException("ISOTP_TIMEOUT_FC", $"No ISO-TP flow control from 0x{RxId:X3} within {Options.NBsTimeoutMs} ms (N_Bs).");
    }

    /// <summary>Receives one complete message. Returns null if nothing starts within <paramref name="timeoutMs"/>.</summary>
    public (byte[] payload, double firstFrameMs)? Receive(int timeoutMs, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            var f = _can.Receive(RxId, (int)Math.Max(1, Math.Min(50, timeoutMs - sw.ElapsedMilliseconds)));
            if (f == null) continue;
            switch (IsoTpFrame.TypeOf(f.Data))
            {
                case IsoTpFrameType.Single:
                    int len = f.Data[0] & 0x0F;
                    return (f.Data.AsSpan(1, len).ToArray(), f.TimestampMs);
                case IsoTpFrameType.First:
                    return (ReceiveMulti(f, ct), f.TimestampMs);
                default:
                    _log.Warn("ISO-TP", $"Ignoring unexpected frame on 0x{RxId:X3}: {Hex.Format(f.Data)}");
                    break;
            }
        }
        return null;
    }

    private byte[] ReceiveMulti(CanFrame ff, CancellationToken ct)
    {
        int total = ((ff.Data[0] & 0x0F) << 8) | ff.Data[1];
        var buf = new byte[total];
        int got = Math.Min(6, total);
        Array.Copy(ff.Data, 2, buf, 0, got);
        _can.Send(TxId, IsoTpFrame.Pad(new byte[] { 0x30, Options.BlockSize, Options.StMin }, Options.Padding));
        byte expect = 1;
        int inBlock = 0;
        while (got < total)
        {
            ct.ThrowIfCancellationRequested();
            var f = _can.Receive(RxId, Options.NCrTimeoutMs)
                    ?? throw new OperationException("ISOTP_TIMEOUT_CF", $"Consecutive frame timeout (N_Cr) after {got}/{total} bytes.");
            if (IsoTpFrame.TypeOf(f.Data) != IsoTpFrameType.Consecutive) continue;
            byte sn = (byte)(f.Data[0] & 0x0F);
            if (sn != expect) throw new OperationException("ISOTP_SEQUENCE", $"ISO-TP sequence error: expected SN {expect:X}, got {sn:X}.");
            int n = Math.Min(7, Math.Min(f.Data.Length - 1, total - got));
            Array.Copy(f.Data, 1, buf, got, n);
            got += n; expect = (byte)((expect + 1) & 0x0F);
            if (Options.BlockSize > 0 && ++inBlock >= Options.BlockSize && got < total)
            {
                inBlock = 0;
                _can.Send(TxId, IsoTpFrame.Pad(new byte[] { 0x30, Options.BlockSize, Options.StMin }, Options.Padding));
            }
        }
        return buf;
    }

    private static void SpinWaitMicroseconds(Stopwatch since, int us)
    {
        double targetMs = us / 1000.0;
        while (since.Elapsed.TotalMilliseconds < targetMs)
        {
            if (targetMs - since.Elapsed.TotalMilliseconds > 2) Thread.Sleep(1); else Thread.SpinWait(50);
        }
    }
}

/// <summary>A complete ISO-TP message rebuilt from captured frames.</summary>
public sealed record IsoTpMessage(uint CanId, byte[] Payload, double StartMs, double EndMs, int FrameCount, string? Error);

/// <summary>
/// Passive reassembler for captures / bus monitoring: never transmits, tolerates both directions,
/// reports sequence errors, truncated messages and padding bytes.
/// </summary>
public sealed class IsoTpReassembler
{
    private sealed class State { public byte[] Buf = Array.Empty<byte>(); public int Got; public byte Expect; public double Start; public int Frames; }
    private readonly Dictionary<uint, State> _open = new();
    public Dictionary<byte, int> PaddingHistogram { get; } = new();
    public int FlowControlFrames { get; private set; }
    public List<(uint id, byte bs, byte st, double t)> FlowControls { get; } = new();

    /// <summary>Feeds a frame; returns a finished message, an error message, or null.</summary>
    public IsoTpMessage? Feed(CanFrame f)
    {
        var d = f.Data;
        switch (IsoTpFrame.TypeOf(d))
        {
            case IsoTpFrameType.Single:
            {
                int len = d[0] & 0x0F;
                for (int i = len + 1; i < d.Length; i++) Count(d[i]);
                IsoTpMessage? aborted = _open.Remove(f.Id, out var st0) ? Aborted(f.Id, st0, f.TimestampMs) : null;
                if (aborted != null) return aborted; // rare; the SF is lost in that case but logged as error
                return new IsoTpMessage(f.Id, d.AsSpan(1, len).ToArray(), f.TimestampMs, f.TimestampMs, 1, null);
            }
            case IsoTpFrameType.First:
            {
                int total = ((d[0] & 0x0F) << 8) | d[1];
                var st = new State { Buf = new byte[total], Got = Math.Min(6, total), Expect = 1, Start = f.TimestampMs, Frames = 1 };
                Array.Copy(d, 2, st.Buf, 0, st.Got);
                IsoTpMessage? prev = _open.TryGetValue(f.Id, out var old) ? Aborted(f.Id, old, f.TimestampMs) : null;
                _open[f.Id] = st;
                return prev;
            }
            case IsoTpFrameType.Consecutive:
            {
                if (!_open.TryGetValue(f.Id, out var st))
                    return new IsoTpMessage(f.Id, d, f.TimestampMs, f.TimestampMs, 1, "Consecutive frame without first frame");
                byte sn = (byte)(d[0] & 0x0F);
                st.Frames++;
                if (sn != st.Expect)
                {
                    _open.Remove(f.Id);
                    return new IsoTpMessage(f.Id, st.Buf.AsSpan(0, st.Got).ToArray(), st.Start, f.TimestampMs, st.Frames,
                        $"Sequence error: expected SN {st.Expect:X}, got {sn:X} after {st.Got}/{st.Buf.Length} bytes");
                }
                int n = Math.Min(d.Length - 1, st.Buf.Length - st.Got);
                Array.Copy(d, 1, st.Buf, st.Got, n);
                for (int i = n + 1; i < d.Length; i++) Count(d[i]);
                st.Got += n; st.Expect = (byte)((st.Expect + 1) & 0x0F);
                if (st.Got >= st.Buf.Length)
                {
                    _open.Remove(f.Id);
                    return new IsoTpMessage(f.Id, st.Buf, st.Start, f.TimestampMs, st.Frames, null);
                }
                return null;
            }
            case IsoTpFrameType.FlowControl:
                FlowControlFrames++;
                FlowControls.Add((f.Id, d[1], d[2], f.TimestampMs));
                for (int i = 3; i < d.Length; i++) Count(d[i]);
                return null;
            default:
                return null;
        }
    }

    public IEnumerable<IsoTpMessage> FlushIncomplete(double t)
    {
        foreach (var kv in _open) yield return Aborted(kv.Key, kv.Value, t);
        _open.Clear();
    }

    private static IsoTpMessage Aborted(uint id, State st, double t) =>
        new(id, st.Buf.AsSpan(0, st.Got).ToArray(), st.Start, t, st.Frames, $"Incomplete multi-frame message: {st.Got}/{st.Buf.Length} bytes");

    private void Count(byte b) => PaddingHistogram[b] = PaddingHistogram.TryGetValue(b, out var c) ? c + 1 : 1;

    public byte? DominantPadding() =>
        PaddingHistogram.Count == 0 ? null : PaddingHistogram.OrderByDescending(kv => kv.Value).First().Key;
}
