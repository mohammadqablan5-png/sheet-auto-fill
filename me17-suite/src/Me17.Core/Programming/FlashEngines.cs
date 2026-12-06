using System.Diagnostics;
using Me17.Core.Engine;
using Me17.Core.Memory;
using Me17.Core.Profiles;
using Me17.Core.Protocols;
using Me17.Core.Protocols.Ccp;

namespace Me17.Core.Programming;

/// <summary>Reads PFLASH/DFLASH through CCP (SET_MTA + UPLOAD), as observed in the read capture.</summary>
public sealed class CcpFlashReader
{
    private readonly EcuSession _s;
    private readonly ISeedKeyProvider? _keys;
    public CcpFlashReader(EcuSession s, ISeedKeyProvider? keys) { _s = s; _keys = keys; }

    public MemoryImage Read(string region, Action<OperationProgress>? progress, CancellationToken ct)
    {
        var p = _s.Profile;
        var ccp = _s.Ccp ?? throw new OperationException("NOT_CONNECTED", "CCP client not available");
        long size = p.MemoryMap?.Region(region)?.Length ?? throw new OperationException("MAP", $"{region} size unknown");
        var startEv = region == "DFLASH" ? p.Ccp.DflashLogicalStart : p.Ccp.PflashLogicalStart;
        uint start = (uint)(startEv.AsLong() ?? throw new OperationException("MAP", $"{region} logical start unknown"));
        ushort station = (ushort)(p.Ccp.StationAddress.AsLong() ?? 0);
        byte ext = (byte)(p.Ccp.AddressExtension.AsLong() ?? throw new OperationException("MAP", "CCP address extension unknown"));
        var sw = Stopwatch.StartNew();
        _s.ActiveProtocol = "CCP";
        bool traceFrames = _s.Can.TraceFrames;
        _s.Can.TraceFrames = false; // ~420k frames for a full PFLASH read; errors are still traced
        _s.Log.Info("READ", $"CCP read {region}: 0x{start:X8} + 0x{size:X} (station 0x{station:X4})");
        try
        {
            ccp.ConnectTo(station, ct);
            if (p.Ccp.SeedKeyRequired.AsBool() == true)
            {
                if (_keys == null) throw new OperationException("NO_KEY", "CCP access requires an authorised key provider.");
                if (!p.Ccp.SeedResource.IsVerified || p.Ccp.SeedResource.AsLong() is not long res)
                    throw new OperationException("NO_KEY", "CCP seed resource is not VERIFIED in the profile.");
                var (prot, seed) = ccp.GetSeed((byte)res, ct);
                if (prot) ccp.Unlock(_keys.ComputeKey("ccp", (byte)res, seed), ct);
            }
            var data = ccp.ReadMemory(start, (int)size, ext, (done, total) =>
                progress?.Invoke(new OperationProgress("READ " + region, done, total, done / Math.Max(0.001, sw.Elapsed.TotalSeconds), sw.Elapsed, "UPLOAD")), ct);
            var img = new MemoryImage(region, (int)size) { Origin = $"ECU read via CCP {DateTime.Now:yyyy-MM-dd HH:mm:ss}" };
            img.Write(0, data, ByteSource.EcuRead);
            _s.Log.Info("READ", $"{region} read complete: {size:N0} B in {sw.Elapsed.TotalSeconds:F1} s, SHA-256 {Hashing.Sha256(img.Data)}");
            return img;
        }
        finally
        {
            ccp.Disconnect(station);
            _s.Can.TraceFrames = traceFrames;
            _s.ActiveProtocol = "KWP2000";
        }
    }
}

public sealed record WriteReport(bool Success, bool Verified, string Message, List<string> Steps, string? ShaWritten, string? ShaReadBack, double Seconds);

/// <summary>
/// Executes the programming sequence recorded in the profile. It does not contain any ECU-specific
/// command of its own: every request comes from a VERIFIED profile step.
/// </summary>
public sealed class KwpProgrammingEngine
{
    private readonly EcuSession _s;
    private readonly ISeedKeyProvider _keys;
    private readonly Func<string, MemoryImage>? _readBack;

    public KwpProgrammingEngine(EcuSession s, ISeedKeyProvider keys, Func<string, MemoryImage>? readBack)
    { _s = s; _keys = keys; _readBack = readBack; }

    public WriteReport Write(MemoryImage image, GateResult gate, Action<OperationProgress>? progress, CancellationToken ct)
    {
        if (!gate.Open) throw new OperationException("GATE", gate.Summary);
        if (_keys.SimulatorOnly && !_s.IsSimulator) throw new OperationException("GATE", "Simulator key provider refused on real hardware.");
        var p = _s.Profile;
        var kwp = _s.RequireKwp();
        var steps = new List<string>();
        var sw = Stopwatch.StartNew();
        var map = p.MemoryMap!;
        var segments = map.LogicalMappings.Where(m => m.Protocol == "kwp-download" && m.Region == image.Region).ToList();
        long total = segments.Sum(m => ProfileNumbers.ParseLong(m.Length) ?? 0);
        long done = 0;
        byte[]? lastSeed = null;
        byte seedLevel = 0;
        bool traceFrames = _s.Can.TraceFrames;
        _s.Can.TraceFrames = false;
        try
        {
            foreach (var step in p.Programming.Sequence)
            {
                ct.ThrowIfCancellationRequested();
                var timing = kwp.Timing with { P2ExtendedMs = Math.Max(kwp.Timing.P2ExtendedMs, step.TimeoutMs ?? 0), MaxTotalMs = Math.Max(kwp.Timing.MaxTotalMs, (step.TimeoutMs ?? 0) * 3) };
                switch (step.Kind)
                {
                    case "delay":
                        Thread.Sleep(step.DelayMs ?? 0);
                        steps.Add($"{step.Name}: waited {step.DelayMs} ms");
                        break;
                    case "seed":
                    {
                        var req = Hex.Parse(step.Request!);
                        seedLevel = req.Length > 1 ? req[1] : (byte)0;
                        var r = kwp.Request(req, ct, timing);
                        if (r.Nrc == 0x37)
                        {
                            int wait = (int)(p.Programming.RequiredTimeDelayMs.AsLong() ?? 10000);
                            steps.Add($"{step.Name}: NRC 0x37 required time delay — waiting {wait} ms before one retry");
                            Thread.Sleep(wait);
                            r = kwp.Request(req, ct, timing);
                        }
                        Ensure(r, step, steps);
                        lastSeed = r.Payload!.AsSpan(2).ToArray();
                        steps.Add($"{step.Name}: seed received ({lastSeed.Length} B)");
                        break;
                    }
                    case "key":
                    {
                        if (lastSeed == null) throw new OperationException("SEQ", "Key step without seed");
                        var key = _keys.ComputeKey("kwp", seedLevel, lastSeed);
                        var r = kwp.Request(Hex.Parse(step.Request!.Replace("{KEY}", Hex.Format(key))), ct, timing);
                        Ensure(r, step, steps);
                        steps.Add($"{step.Name}: access granted");
                        break;
                    }
                    case "download":
                        foreach (var seg in segments)
                        {
                            long logical = ProfileNumbers.ParseLong(seg.LogicalStart) ?? throw new OperationException("MAP", "segment without logical start");
                            int off = (int)(ProfileNumbers.ParseLong(seg.FileOffset) ?? 0), len = (int)(ProfileNumbers.ParseLong(seg.Length) ?? 0);
                            done = DownloadSegment(kwp, step, timing, image, logical, off, len, done, total, sw, progress, steps, ct);
                        }
                        break;
                    default: // request / routine / reset / exit
                    {
                        var r = kwp.Request(Hex.Parse(step.Request!), ct, timing);
                        Ensure(r, step, steps);
                        steps.Add($"{step.Name}: {Hex.Format(r.Payload!)}{(r.PendingCount > 0 ? $" after {r.PendingCount}× pending ({r.ElapsedMs / 1000:F1} s)" : "")}");
                        break;
                    }
                }
            }
        }
        catch (OperationException ex) when (ex.Code == "NRC_72")
        {
            steps.Add("NRC 0x72 general programming failure — the ECU flash content is now undefined. Do NOT power off; follow the recovery procedure.");
            return new WriteReport(false, false, ex.Message, steps, Hashing.Sha256(image.Data), null, sw.Elapsed.TotalSeconds);
        }
        finally { _s.Can.TraceFrames = traceFrames; }

        // Transfer success is not proof of a correct flash: read back and compare.
        if (_readBack == null)
            return new WriteReport(false, false, "Transfer finished but read-back verification is unavailable — result UNVERIFIED.", steps, Hashing.Sha256(image.Data), null, sw.Elapsed.TotalSeconds);
        var back = _readBack(image.Region);
        var cmp = BinaryCompare.Compare(image.Data, back.Data);
        steps.Add(cmp.Identical ? "Read-back: identical (SHA-256 match)" : $"Read-back: {cmp.DifferentBytes:N0} bytes differ in {cmp.Ranges.Count} ranges");
        return new WriteReport(cmp.Identical, true, cmp.Identical ? "Write verified by read-back." : "VERIFY FAILED: flash content differs from the file.",
            steps, cmp.ShaA, cmp.ShaB, sw.Elapsed.TotalSeconds);
    }

    private static void Ensure(DiagResponse r, ProgrammingStep step, List<string> steps)
    {
        if (r.Positive)
        {
            if (step.Positive != null && !Hex.Format(r.Payload!).StartsWith(Hex.Format(Hex.Parse(step.Positive))))
                throw new OperationException("UNEXPECTED", $"{step.Name}: unexpected response {Hex.Format(r.Payload!)}");
            return;
        }
        steps.Add($"{step.Name}: FAILED — {r}");
        throw new OperationException(r.Nrc is byte n ? $"NRC_{n:X2}" : "TIMEOUT", $"{step.Name} failed: {r}");
    }

    private long DownloadSegment(Protocols.Kwp2000.Kwp2000Client kwp, ProgrammingStep step, DiagTiming timing, MemoryImage img, long logical, int off, int len,
                                 long done, long total, Stopwatch sw, Action<OperationProgress>? progress, List<string> steps, CancellationToken ct)
    {
        string req = step.Request!
            .Replace("{ADDR24}", $"{(logical >> 16) & 0xFF:X2} {(logical >> 8) & 0xFF:X2} {logical & 0xFF:X2}")
            .Replace("{ADDR32}", $"{(logical >> 24) & 0xFF:X2} {(logical >> 16) & 0xFF:X2} {(logical >> 8) & 0xFF:X2} {logical & 0xFF:X2}")
            .Replace("{SIZE24}", $"{(len >> 16) & 0xFF:X2} {(len >> 8) & 0xFF:X2} {len & 0xFF:X2}")
            .Replace("{SIZE32}", $"{(len >> 24) & 0xFF:X2} {(len >> 16) & 0xFF:X2} {(len >> 8) & 0xFF:X2} {len & 0xFF:X2}");
        var r = kwp.Request(Hex.Parse(req), ct, timing);
        Ensure(r, step, steps);
        int maxBlock = r.Payload!.Length == 2 ? r.Payload[1] : r.Payload.Length >= 3 ? r.Payload[1] << 8 | r.Payload[2] : 0;
        int chunk = (int)(_s.Profile.Programming.TransferBlockSize.AsLong() ?? Math.Max(1, maxBlock - 1));
        if (maxBlock > 0) chunk = Math.Min(chunk, maxBlock - 1);
        steps.Add($"RequestDownload 0x{logical:X} len {len:N0}: max block {maxBlock}, using {chunk} B");
        int pos = 0;
        while (pos < len)
        {
            ct.ThrowIfCancellationRequested();
            int n = Math.Min(chunk, len - pos);
            var block = new byte[n + 1];
            block[0] = 0x36;
            Array.Copy(img.Data, off + pos, block, 1, n);
            var tr = kwp.Request(block, ct, timing);
            if (!tr.Positive)
            {
                steps.Add($"TransferData at +0x{pos:X}: {tr}");
                throw new OperationException(tr.Nrc is byte nn ? $"NRC_{nn:X2}" : "TIMEOUT", $"TransferData failed at offset 0x{off + pos:X}: {tr}");
            }
            pos += n; done += n;
            if ((pos & 0xFFF) < n || pos == len)
                progress?.Invoke(new OperationProgress("WRITE " + img.Region, done, total, done / Math.Max(0.001, sw.Elapsed.TotalSeconds), sw.Elapsed, "TransferData"));
        }
        var ex = kwp.Request(new byte[] { 0x37 }, ct, timing);
        if (!ex.Positive) throw new OperationException(ex.Nrc is byte en ? $"NRC_{en:X2}" : "TIMEOUT", $"RequestTransferExit failed: {ex}");
        steps.Add($"Segment 0x{logical:X}: {len:N0} B transferred, exit OK");
        return done;
    }
}
