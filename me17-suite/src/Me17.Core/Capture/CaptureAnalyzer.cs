using Me17.Core.Can;
using Me17.Core.Engine;
using Me17.Core.Evidence;
using Me17.Core.IsoTp;
using Me17.Core.Protocols.Ccp;
using Me17.Core.Protocols.Kwp2000;
using Me17.Core.Protocols.Obd2;
using UdsDefs = Me17.Core.Protocols.Uds.Uds;

namespace Me17.Core.Capture;

public sealed class CaptureAnalysis
{
    public required CaptureFile File { get; init; }
    public List<IdStat> Ids { get; } = new();
    public List<(uint tester, uint ecu, string protocol, int messages)> Channels { get; } = new();
    public List<DiagTransaction> Transactions { get; } = new();
    public List<CcpTransaction> CcpTransactions { get; } = new();
    public List<IsoTpMessage> IsoTpErrors { get; } = new();
    public List<Phase> Phases { get; } = new();
    public List<ProtocolSwitch> Switches { get; } = new();
    public List<Finding> Findings { get; } = new();
    public List<TimingStat> Timing { get; } = new();
    public List<UnknownTraffic> Unknown { get; } = new();
    public List<NrcEvent> NrcEvents { get; } = new();
    public byte? IsoTpPadding { get; set; }
    public List<(uint id, byte bs, byte st)> FlowControlParams { get; } = new();
    public int? InferredBitrate { get; set; }
    public string BitrateReason { get; set; } = "";
    public double BusLoadPercent { get; set; }
    public CcpReconstruction? CcpRead { get; set; }
    public ProgrammingAnalysis? Programming { get; set; }
    public Dictionary<string, string> ObservedIdentity { get; } = new();
    public List<string> DtcObservations { get; } = new();
    public string SourceName => System.IO.Path.GetFileName(File.Path);
}

/// <summary>
/// Independent re-analysis of a raw CAN capture: nothing is taken from a report's own labels; every frame is
/// classified from its bytes and its timing.
/// </summary>
public static class CaptureAnalyzer
{
    public static CaptureAnalysis Analyze(CaptureFile cap, byte[]? referenceBin = null, long expectedFlashSize = 0x100000, long expectedDflashSize = 0x4000)
    {
        var a = new CaptureAnalysis { File = cap };
        var frames = cap.Frames;
        string src = System.IO.Path.GetFileName(cap.Path);

        // ---- 1. Bitrate
        InferBitrate(a);

        // ---- 2. CCP channel detection (pairs of 8-byte IDs with counter echo)
        var ccpPairs = DetectCcp(frames);

        // ---- 3. ISO-TP channels
        var isoIds = new HashSet<uint>();
        var byId = frames.GroupBy(f => f.Id).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var (id, list) in byId)
        {
            if (ccpPairs.Any(p => p.cro == id || p.dto == id)) continue;
            int valid = list.Count(f => IsoTpFrame.TypeOf(f.Data) != IsoTpFrameType.Invalid);
            if (valid >= Math.Max(1, list.Count * 0.9)) isoIds.Add(id);
        }

        // reassemble per id
        var asm = new IsoTpReassembler();
        var messages = new List<(IsoTpMessage msg, int line)>();
        for (int i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            if (!isoIds.Contains(f.Id)) continue;
            var m = asm.Feed(f);
            if (m == null) continue;
            if (m.Error != null) a.IsoTpErrors.Add(m); else messages.Add((m, cap.Lines[i]));
        }
        foreach (var m in asm.FlushIncomplete(frames.Count > 0 ? frames[^1].TimestampMs : 0)) a.IsoTpErrors.Add(m);
        a.IsoTpPadding = asm.DominantPadding();
        foreach (var fc in asm.FlowControls.DistinctBy(x => (x.id, x.bs, x.st))) a.FlowControlParams.Add((fc.id, fc.bs, fc.st));

        // roles: tester ids send requests (<0x40 or 0x80..0xBF), ecu ids send responses (0x40..0x7F, 0xC0+)
        var reqScore = new Dictionary<uint, int>(); var rspScore = new Dictionary<uint, int>();
        foreach (var (m, _) in messages)
        {
            if (m.Payload.Length == 0) continue;
            byte s = m.Payload[0];
            bool isRsp = s == 0x7F || (s >= 0x40 && s < 0x80) || s >= 0xC0;
            var d = isRsp ? rspScore : reqScore;
            d[m.CanId] = d.GetValueOrDefault(m.CanId) + 1;
        }
        var testerIds = reqScore.Where(kv => kv.Value > rspScore.GetValueOrDefault(kv.Key)).Select(kv => kv.Key).ToHashSet();
        var ecuIds = rspScore.Where(kv => kv.Value >= reqScore.GetValueOrDefault(kv.Key)).Select(kv => kv.Key).ToHashSet();

        // ---- 4. Transactions
        BuildTransactions(a, messages, testerIds, ecuIds);

        // ---- 5. channel pairs + protocol per pair
        foreach (var g in a.Transactions.GroupBy(t => (t.TxId, t.RxId)))
        {
            var proto = g.GroupBy(t => t.Protocol).OrderByDescending(x => x.Count()).First().Key;
            a.Channels.Add((g.Key.TxId, g.Key.RxId, proto, g.Count()));
            if (g.Key.RxId != 0)
                a.Findings.Add(new Finding($"channel.{proto.ToLowerInvariant()}", $"TX 0x{g.Key.TxId:X3} / RX 0x{g.Key.RxId:X3}", EvidenceStatus.Verified,
                    $"{src}: {g.Count()} request/response pairs"));
        }
        foreach (var p in ccpPairs)
        {
            a.Channels.Add((p.cro, p.dto, "CCP", p.matches));
            a.Findings.Add(new Finding("channel.ccp", $"CRO 0x{p.cro:X3} / DTO 0x{p.dto:X3}", EvidenceStatus.Verified,
                $"{src}: {p.matches} CRO frames answered with matching DTO counter"));
        }

        // ---- 6. CCP transactions + reconstruction
        foreach (var p in ccpPairs)
        {
            var ccp = CcpAnalyzer.Decode(cap, p.cro, p.dto);
            a.CcpTransactions.AddRange(ccp);
            a.CcpRead = CcpAnalyzer.Reconstruct(cap, ccp, referenceBin, new[] { ("PFLASH", expectedFlashSize), ("DFLASH", expectedDflashSize) });
            CcpAnalyzer.AddFindings(a, src);
        }

        // ---- 7. KWP programming flow
        a.Programming = ProgrammingAnalyzer.Analyze(a.Transactions, referenceBin);
        if (a.Programming != null) ProgrammingAnalyzer.AddFindings(a, src);

        // ---- 8. ID statistics + unknown traffic
        foreach (var (id, list) in byId.OrderBy(k => k.Key))
        {
            double minGap = double.MaxValue, sum = 0;
            for (int i = 1; i < list.Count; i++) { var g = list[i].TimestampMs - list[i - 1].TimestampMs; sum += g; if (g < minGap) minGap = g; }
            string role, proto;
            var cp = ccpPairs.FirstOrDefault(p => p.cro == id || p.dto == id);
            if (cp.matches > 0) { proto = "CCP"; role = cp.cro == id ? "CRO (master→ECU)" : "DTO (ECU→master)"; }
            else if (isoIds.Contains(id))
            {
                var ch = a.Channels.FirstOrDefault(c => c.tester == id || c.ecu == id);
                proto = ch.protocol ?? "ISO-TP";
                role = testerIds.Contains(id) ? "tester request" : ecuIds.Contains(id) ? "ECU response" : "ISO-TP";
            }
            else { proto = "unknown"; role = "unclassified"; }
            a.Ids.Add(new IdStat(id, list.Count, list[0].TimestampMs, list[^1].TimestampMs, list.Count > 1 ? minGap : 0,
                list.Count > 1 ? sum / (list.Count - 1) : 0, list.GroupBy(f => f.Dlc).ToDictionary(g => g.Key, g => g.Count()),
                role, proto, Hex.Format(list[0].Data)));
            if (proto == "unknown")
            {
                int first = cap.Lines[frames.IndexOf(list[0])];
                a.Unknown.Add(new UnknownTraffic(id, list.Count, Hex.Format(list[0].Data), first,
                    list.Count > 20 && list.Count > 1 && (sum / (list.Count - 1)) > 5 ? "periodic broadcast (not diagnostic)" : "not ISO-TP / not CCP"));
            }
        }
        foreach (var t in a.Transactions.Where(t => t.Service.StartsWith("Unknown")))
            a.Unknown.Add(new UnknownTraffic(t.TxId, 1, Hex.FormatRedacted(t.Request), t.RequestLine, $"{t.Protocol} request with unknown service"));
        foreach (var e in a.IsoTpErrors)
            a.Unknown.Add(new UnknownTraffic(e.CanId, e.FrameCount, Hex.Format(e.Payload.AsSpan(0, Math.Min(16, e.Payload.Length))), 0, "ISO-TP: " + e.Error));

        // ---- 9. Phases and switches
        BuildPhases(a);

        // ---- 10. Timing statistics
        foreach (var g in a.Transactions.Where(t => t.LatencyMs != null).GroupBy(t => t.Service))
        {
            var l = g.Select(t => t.LatencyMs!.Value).ToList();
            a.Timing.Add(new TimingStat($"{g.First().Protocol} {g.Key} response", l.Count, l.Min(), l.Average(), l.Max()));
        }
        var gaps = new List<double>();
        for (int i = 1; i < a.Transactions.Count; i++)
        {
            var prev = a.Transactions[i - 1];
            if (prev.ResponseMs is double end && prev.TxId == a.Transactions[i].TxId)
            {
                var gap = a.Transactions[i].RequestMs - end;
                if (gap >= 0 && gap < 5000) gaps.Add(gap);
            }
        }
        if (gaps.Count > 0) a.Timing.Add(new TimingStat("Tester gap (response → next request)", gaps.Count, gaps.Min(), gaps.Average(), gaps.Max()));
        var ccpLat = a.CcpTransactions.Where(t => t.LatencyMs != null).Select(t => t.LatencyMs!.Value).ToList();
        if (ccpLat.Count > 0) a.Timing.Add(new TimingStat("CCP CRO → DTO", ccpLat.Count, ccpLat.Min(), ccpLat.Average(), ccpLat.Max()));

        // ---- 11. general findings
        if (a.IsoTpPadding is byte pad)
            a.Findings.Add(new Finding("isotp.padding", $"0x{pad:X2}", EvidenceStatus.Verified, $"{src}: dominant unused-byte value in ISO-TP frames"));
        foreach (var fc in a.FlowControlParams)
            a.Findings.Add(new Finding($"isotp.flowControl.0x{fc.id:X3}", $"BS={fc.bs} STmin=0x{fc.st:X2}", EvidenceStatus.Verified, $"{src}: flow control frames"));
        if (cap.HeaderBitrate is int hb)
            a.Findings.Add(new Finding("bus.bitrate", hb.ToString(), EvidenceStatus.Verified, $"{src}: file header '{cap.HeaderBitrateText}'"));
        else if (a.InferredBitrate is int ib)
            a.Findings.Add(new Finding("bus.bitrate", ib.ToString(), EvidenceStatus.Inferred, $"{src}: {a.BitrateReason}"));
        a.Findings.Add(new Finding("bus.idLength", frames.Any(f => f.Extended) ? "29-bit present" : "11-bit only",
            frames.Count > 0 ? EvidenceStatus.Verified : EvidenceStatus.Unknown, $"{src}: {frames.Count} frames"));

        foreach (var t in a.Transactions.Where(t => t.Positive))
        {
            var key = $"{t.Protocol}:{Hex.FormatRedacted(t.Request)}";
            if (t.Request.Length <= 4 && !a.Findings.Any(f => f.Key == "request." + key))
                a.Findings.Add(new Finding("request." + key, $"positive {(t.Response![0] == 0x67 ? Hex.FormatRedacted(t.Response) : Hex.Format(t.Response!.AsSpan(0, Math.Min(4, t.Response!.Length))) + "…")}",
                    EvidenceStatus.Verified, $"{src} line {t.RequestLine}: {t.Service}, latency {t.LatencyMs:F1} ms, total {t.TotalMs:F1} ms"));
        }
        return a;
    }

    private static void InferBitrate(CaptureAnalysis a)
    {
        var f = a.File.Frames;
        double bound = 0;
        double busy = 0;
        for (int i = 1; i < f.Count; i++)
        {
            double dt = f[i].TimestampMs - f[i - 1].TimestampMs;
            busy += f[i].NominalBits;
            if (dt <= 0) continue;
            // frame i needs at least its own bits + 3 bit inter-frame space after frame i-1 ended
            double minRate = (f[i].NominalBits + 3) / (dt / 1000.0);
            if (minRate > bound) bound = minRate;
        }
        int[] std = { 33333, 50000, 83333, 100000, 125000, 250000, 500000, 800000, 1000000 };
        if (f.Count < 50 || bound == 0)
        {
            a.BitrateReason = "too few frames to infer";
            if (a.File.HeaderBitrate is int hb && a.File.DurationMs > 0) a.BusLoadPercent = Math.Round(busy / (hb * a.File.DurationMs / 1000.0) * 100, 2);
            return;
        }
        var pick = std.FirstOrDefault(s => s >= bound * 0.98);
        a.InferredBitrate = pick == 0 ? null : pick;
        a.BitrateReason = $"densest frame spacing requires ≥ {bound / 1000:F0} kbit/s; lowest standard rate consistent with all gaps: {pick / 1000} kbit/s (timestamp resolution limits certainty)";
        if ((a.File.HeaderBitrate ?? a.InferredBitrate) is int br && a.File.DurationMs > 0)
            a.BusLoadPercent = Math.Round(busy / (br * a.File.DurationMs / 1000.0) * 100, 2);
    }

    private static List<(uint cro, uint dto, int matches)> DetectCcp(List<CanFrame> frames)
    {
        // candidate: frame on X with byte0 = CCP command, followed within 100 ms by frame on Y with FF ?? ctr
        var counts = new Dictionary<(uint, uint), int>();
        var lastCro = new Dictionary<uint, (byte ctr, double t)>();
        for (int i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            if (f.Dlc == 8 && Ccp.Commands.ContainsKey(f.Data[0])) lastCro[f.Id] = (f.Data[1], f.TimestampMs);
            if (f.Dlc >= 3 && f.Data[0] == 0xFF)
                foreach (var (id, c) in lastCro)
                    if (id != f.Id && c.ctr == f.Data[2] && f.TimestampMs - c.t < 100)
                        counts[(id, f.Id)] = counts.GetValueOrDefault((id, f.Id)) + 1;
        }
        return counts.Where(kv => kv.Value >= 3).Select(kv => (kv.Key.Item1, kv.Key.Item2, kv.Value))
            .OrderByDescending(x => x.Value).Take(1).ToList();
    }

    private static string ClassifyProtocol(byte[] req)
    {
        byte s = req[0];
        if (s is >= 0x01 and <= 0x0A) return "OBD-II";
        // UDS-only service ids
        if (s is 0x19 or 0x28 or 0x29 or 0x2A or 0x2E or 0x87) return "UDS";
        if (s == 0x22 && req.Length == 3) return "UDS?";
        if (s == 0x10 && req.Length >= 2 && req[1] is 0x01 or 0x02 or 0x03) return "UDS?";
        // KWP2000-only service ids
        if (s is 0x17 or 0x18 or 0x1A or 0x21 or 0x3B or 0x12 or 0x13 or 0x20 or 0x30 or 0x32 or 0x33 or 0x38 or 0x83) return "KWP2000";
        if (s == 0x10 && req.Length >= 2 && req[1] >= 0x80) return "KWP2000";
        return "KWP2000?";
    }

    private static void BuildTransactions(CaptureAnalysis a, List<(IsoTpMessage msg, int line)> msgs, HashSet<uint> testers, HashSet<uint> ecus)
    {
        // Resolve the "?" protocols by majority vote per tester id
        var vote = new Dictionary<uint, Dictionary<string, int>>();
        foreach (var (m, _) in msgs.Where(x => testers.Contains(x.msg.CanId) && x.msg.Payload.Length > 0))
        {
            var p = ClassifyProtocol(m.Payload);
            if (p.EndsWith('?') || p == "OBD-II") continue;
            var d = vote.TryGetValue(m.CanId, out var v) ? v : vote[m.CanId] = new();
            d[p] = d.GetValueOrDefault(p) + 1;
        }
        string Resolve(uint tx, byte[] req)
        {
            var p = ClassifyProtocol(req);
            if (!p.EndsWith('?')) return p;
            if (vote.TryGetValue(tx, out var d) && d.Count > 0) return d.OrderByDescending(kv => kv.Value).First().Key;
            return p.TrimEnd('?');
        }

        int idx = 0;
        for (int i = 0; i < msgs.Count; i++)
        {
            var (req, line) = msgs[i];
            if (!testers.Contains(req.CanId) || req.Payload.Length == 0) continue;
            string proto = Resolve(req.CanId, req.Payload);
            byte sid = req.Payload[0];
            byte expectPos = (byte)(sid + 0x40);
            byte[]? rsp = null; double? rspT = null, firstT = null; byte? nrc = null; bool pos = false;
            var pend = new List<double>();
            uint rxId = 0;
            for (int j = i + 1; j < msgs.Count; j++)
            {
                var (m, _) = msgs[j];
                if (testers.Contains(m.CanId)) break; // next request — this one stays unanswered or is complete
                if (!ecus.Contains(m.CanId) || m.Payload.Length == 0) continue;
                var p = m.Payload;
                if (p[0] == 0x7F && p.Length >= 3 && p[1] == sid)
                {
                    firstT ??= m.StartMs;
                    rxId = m.CanId;
                    if (p[2] == 0x78) { pend.Add(m.StartMs - req.EndMs); continue; }
                    rsp = p; rspT = m.EndMs; nrc = p[2]; break;
                }
                if (p[0] == expectPos)
                {
                    firstT ??= m.StartMs;
                    rxId = m.CanId; rsp = p; rspT = m.EndMs; pos = true; break;
                }
            }
            string service = proto switch
            {
                "OBD-II" => Obd2.ModeName(sid),
                "UDS" => UdsDefs.ServiceName(sid),
                _ => Kwp.ServiceName(sid),
            };
            string? nrcText = nrc is byte n ? (proto == "UDS" ? UdsDefs.NrcName(n) : Kwp.NrcName(n)) : null;
            var tr = new DiagTransaction(idx++, proto, req.CanId, rxId, req.StartMs, line, req.Payload, rsp, rspT,
                firstT is double ft ? ft - req.EndMs : null, rspT is double rt ? rt - req.StartMs : null,
                pos, nrc, nrcText, pend.Count, pend, service, rsp == null ? (pend.Count > 0 ? "pending, final response not captured" : "no response captured") : null);
            a.Transactions.Add(tr);
            if (nrc is byte nn)
                a.NrcEvents.Add(new NrcEvent(rspT ?? req.StartMs, line, proto, sid, nn, nrcText!, $"{service} {Hex.Format(req.Payload.AsSpan(0, Math.Min(8, req.Payload.Length)))}"));
            if (pend.Count > 0)
                a.NrcEvents.Add(new NrcEvent(req.StartMs, line, proto, sid, 0x78, "responsePending",
                    $"{service}: {pend.Count}× 0x78, final after {tr.TotalMs?.ToString("F0") ?? "?"} ms"));

            // decode payloads that carry identity / DTC information
            if (pos && rsp != null) Observe(a, proto, req.Payload, rsp);
        }
    }

    private static void Observe(CaptureAnalysis a, string proto, byte[] req, byte[] rsp)
    {
        if (proto == "KWP2000" && req[0] == 0x1A && req.Length >= 2 && rsp.Length > 2)
        {
            string key = $"1A {req[1]:X2}";
            var body = rsp.AsSpan(2);
            a.ObservedIdentity[key] = (Hex.AsciiOrNull(body) is string s ? $"\"{s}\"  " : "") + Hex.Format(body);
        }
        else if (proto == "OBD-II" && req[0] == 0x09 && req.Length >= 2 && req[1] == 0x06)
        {
            try { a.ObservedIdentity["09 06 CVN"] = string.Join(", ", Obd2.ParseCvn(rsp)); } catch { }
        }
        else if (proto == "OBD-II" && req[0] == 0x09 && req.Length >= 2 && req[1] == 0x02)
        {
            var vin = Obd2.ParseVin(rsp);
            if (vin != null) a.ObservedIdentity["09 02 VIN"] = vin;
        }
        else if (proto == "KWP2000" && req[0] == 0x18 && rsp[0] == 0x58)
        {
            var (n, list, issue) = Kwp.ParseDtcResponse(rsp);
            a.DtcObservations.Add($"{Hex.Format(req)} → {n} DTC(s): " +
                string.Join(", ", list.Select(d => $"{Obd2.DtcToText(d.code)} (0x{d.code:X4}, status 0x{d.status:X2})")) +
                (issue != null ? $"  ⚠ {issue}" : ""));
        }
    }

    private static void BuildPhases(CaptureAnalysis a)
    {
        var events = new List<(double t, string proto, string tag, int line)>();
        foreach (var t in a.Transactions) events.Add((t.RequestMs, t.Protocol, Tag(t.Request), t.RequestLine));
        // CCP: sample every UPLOAD burst coarsely so phases stay readable
        foreach (var c in a.CcpTransactions) events.Add((c.CroMs, "CCP", c.Cmd == Ccp.Upload || c.Cmd == Ccp.ShortUp ? "ccp-read" : "ccp-" + Ccp.CommandName(c.Cmd).ToLowerInvariant(), c.CroLine));
        events.Sort((x, y) => x.t.CompareTo(y.t));
        if (events.Count == 0) return;

        string? lastProto = null;
        foreach (var e in events)
        {
            if (lastProto != null && e.proto != lastProto) a.Switches.Add(new ProtocolSwitch(e.t, lastProto, e.proto, e.line));
            lastProto = e.proto;
        }

        int start = 0, pi = 0;
        for (int i = 1; i <= events.Count; i++)
        {
            bool split = i == events.Count || events[i].t - events[i - 1].t > 2000 || events[i].proto != events[i - 1].proto;
            if (!split) continue;
            var seg = events.GetRange(start, i - start);
            var tags = seg.GroupBy(x => x.tag).OrderByDescending(g => g.Count()).Select(g => $"{g.Key}×{g.Count()}");
            a.Phases.Add(new Phase(pi++, Name(seg.Select(s => s.tag).ToHashSet()), seg[0].proto, seg[0].t, seg[^1].t, seg.Count, string.Join(", ", tags.Take(6))));
            start = i;
        }
    }

    private static string Tag(byte[] r) => r[0] switch
    {
        0x3E => "tester-present", 0x1A => "identification", 0x09 when r.Length > 1 && r[1] == 0x06 => "cvn",
        0x09 => "vehicle-info", 0x18 or 0x17 or 0x13 or 0x19 or 0x03 or 0x07 or 0x0A => "dtc-read", 0x14 or 0x04 => "dtc-clear",
        0x10 => $"session-{(r.Length > 1 ? r[1].ToString("X2") : "?")}", 0x27 => "security-access", 0x31 => "routine",
        0x34 => "request-download", 0x36 => "transfer-data", 0x37 => "transfer-exit", 0x11 => "ecu-reset",
        0x35 => "request-upload", 0x23 => "read-memory", 0x3D => "write-memory", 0x21 or 0x22 => "read-data",
        0x3B or 0x2E => "write-data", 0x85 => "dtc-setting", 0x28 => "comm-control", _ => $"sid-{r[0]:X2}",
    };

    private static string Name(HashSet<string> tags)
    {
        if (tags.Contains("transfer-data") || tags.Contains("request-download")) return "Programming (download)";
        if (tags.Contains("ccp-read")) return "CCP memory read";
        if (tags.Any(t => t.StartsWith("ccp-"))) return "CCP session control";
        if (tags.Contains("security-access")) return "Security access";
        if (tags.Contains("dtc-clear")) return "Clear DTC";
        if (tags.Contains("dtc-read")) return "Read DTC";
        if (tags.Contains("identification") || tags.Contains("cvn")) return "Identification";
        if (tags.Contains("ecu-reset")) return "ECU reset";
        if (tags.All(t => t == "tester-present")) return "Keep-alive";
        return "Diagnostics";
    }
}
