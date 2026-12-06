using System.Diagnostics;
using Me17.Core.Engine;
using Me17.Core.IsoTp;

namespace Me17.Core.Protocols;

public sealed record DiagResponse(byte[] Request, byte[]? Payload, bool Positive, byte? Nrc, double ElapsedMs, int PendingCount, string? NrcText)
{
    public bool TimedOut => Payload == null;
    public override string ToString() => TimedOut ? "TIMEOUT"
        : Positive ? $"+ {Hex.Format(Payload!)} ({ElapsedMs:F1} ms)"
        : $"NRC 0x{Nrc:X2} {NrcText} ({ElapsedMs:F1} ms)";
}

public sealed record DiagTiming
{
    /// <summary>Normal response timeout (ms).</summary>
    public int P2Ms { get; init; } = 1000;
    /// <summary>Extended timeout after NRC 0x78 (ms). Each new 0x78 restarts it.</summary>
    public int P2ExtendedMs { get; init; } = 20000;
    /// <summary>Absolute cap for a single request incl. all 0x78 (ms).</summary>
    public int MaxTotalMs { get; init; } = 120000;
}

/// <summary>
/// Request/response engine shared by KWP2000-on-CAN and UDS. Both use "positive = SID + 0x40" and
/// "7F SID NRC" negative responses, so the transport logic is identical; the service/NRC tables differ.
/// NRC 0x78 (response pending) is never treated as failure: the client keeps waiting.
/// </summary>
public abstract class DiagnosticClient
{
    protected readonly IsoTpLink Link;
    protected readonly TraceLog Log;
    public DiagTiming Timing { get; set; }
    public abstract string ProtocolName { get; }
    public double LastResponseMs { get; private set; }

    protected DiagnosticClient(IsoTpLink link, TraceLog log, DiagTiming? timing = null)
    {
        Link = link; Log = log; Timing = timing ?? new DiagTiming();
    }

    public abstract string DescribeNrc(byte nrc);

    /// <summary>Security access seeds and keys are never written to the trace: only SID, level and length.</summary>
    public static string Redact(byte[] msg) => Hex.FormatRedacted(msg);
    public abstract string DescribeService(byte sid);

    public DiagResponse Request(byte[] request, CancellationToken ct = default, DiagTiming? timing = null)
    {
        var t = timing ?? Timing;
        Link.FlushRx();
        Log.Write(TraceKind.Protocol, ProtocolName, $">> {Redact(request)}   [{DescribeService(request[0])}]");
        var sw = Stopwatch.StartNew();
        Link.Send(request, ct);
        int pending = 0;
        int window = t.P2Ms;
        var windowStart = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < t.MaxTotalMs)
        {
            int left = window - (int)windowStart.ElapsedMilliseconds;
            if (left <= 0) break;
            var msg = Link.Receive(left, ct);
            if (msg == null) break;
            var p = msg.Value.payload;
            if (p.Length >= 3 && p[0] == 0x7F && p[1] == request[0])
            {
                if (p[2] == 0x78)
                {
                    pending++;
                    Log.Write(TraceKind.Protocol, ProtocolName, $"<< {Hex.Format(p)}   [response pending #{pending}, {sw.ElapsedMilliseconds} ms]");
                    window = t.P2ExtendedMs;
                    windowStart.Restart();
                    continue;
                }
                LastResponseMs = sw.Elapsed.TotalMilliseconds;
                var txt = DescribeNrc(p[2]);
                Log.Write(TraceKind.Warning, ProtocolName, $"<< {Hex.Format(p)}   [NRC 0x{p[2]:X2} {txt}]");
                return new DiagResponse(request, p, false, p[2], LastResponseMs, pending, txt);
            }
            if (p.Length >= 1 && p[0] == (byte)(request[0] + 0x40))
            {
                LastResponseMs = sw.Elapsed.TotalMilliseconds;
                Log.Write(TraceKind.Protocol, ProtocolName, $"<< {Redact(p)}   [{LastResponseMs:F1} ms]");
                return new DiagResponse(request, p, true, null, LastResponseMs, pending, null);
            }
            Log.Warn(ProtocolName, $"<< {Hex.Format(p)}   [unrelated response ignored]");
        }
        Log.Error(ProtocolName, $"No response to {Hex.Format(request)} (P2={t.P2Ms} ms, pending={pending})");
        return new DiagResponse(request, null, false, null, sw.Elapsed.TotalMilliseconds, pending, "timeout");
    }

    /// <summary>Like <see cref="Request"/> but throws on negative response / timeout.</summary>
    public byte[] RequestPositive(byte[] request, CancellationToken ct = default, DiagTiming? timing = null)
    {
        var r = Request(request, ct, timing);
        if (r.TimedOut) throw new OperationException("TIMEOUT", $"{ProtocolName}: no response to {Hex.Format(request)}");
        if (!r.Positive) throw new OperationException($"NRC_{r.Nrc:X2}", $"{ProtocolName}: {DescribeService(request[0])} rejected — NRC 0x{r.Nrc:X2} {r.NrcText}");
        return r.Payload!;
    }
}
