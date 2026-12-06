using System.Text;
using System.Text.Json;
using Me17.Core.Engine;
using Me17.Core.Evidence;
using Me17.Core.Protocols.Ccp;

namespace Me17.Core.Capture;

public static class CaptureReport
{
    public static string ToMarkdown(CaptureAnalysis a, int maxRows = 80)
    {
        var f = a.File;
        var sb = new StringBuilder();
        sb.AppendLine($"## Capture: `{a.SourceName}`");
        sb.AppendLine();
        sb.AppendLine("| Item | Value |\n|---|---|");
        sb.AppendLine($"| Format | {f.Format} |");
        sb.AppendLine($"| Lines / frames | {f.TotalLines:N0} lines, {f.Frames.Count:N0} frames, {f.CommentLines + f.HeaderLines:N0} comment/header, {f.UnparsedCount:N0} unparsed, {f.ErrorFrames} error frames |");
        sb.AppendLine($"| Duration | {f.DurationMs / 1000:F3} s |");
        sb.AppendLine($"| Timestamp unit | {f.TimestampUnit} ({f.TimestampUnitReason}) |");
        sb.AppendLine($"| Bitrate | {(f.HeaderBitrate is int hb ? $"{hb} (file header, VERIFIED)" : a.InferredBitrate is int ib ? $"{ib} (INFERRED: {a.BitrateReason})" : "UNKNOWN")} |");
        sb.AppendLine($"| Bus load | {a.BusLoadPercent:F2} % (approx.) |");
        sb.AppendLine($"| ISO-TP padding | {(a.IsoTpPadding is byte pad ? $"0x{pad:X2}" : "none observed")} |");
        foreach (var w in f.Warnings) sb.AppendLine($"| ⚠ Warning | {w} |");
        sb.AppendLine();

        sb.AppendLine("### CAN identifiers\n\n| ID | Frames | Role | Protocol | Avg gap ms | Min gap ms | DLC | First frame |\n|---|---|---|---|---|---|---|---|");
        foreach (var i in a.Ids)
            sb.AppendLine($"| 0x{i.Id:X3} | {i.Count:N0} | {i.Role} | {i.Protocol} | {i.AvgGapMs:F2} | {i.MinGapMs:F3} | {string.Join(" ", i.DlcHistogram.Select(kv => $"{kv.Key}:{kv.Value}"))} | `{i.Sample}` |");
        sb.AppendLine();

        if (a.Phases.Count > 0)
        {
            sb.AppendLine("### Phases (sequence of operations)\n\n| # | Phase | Protocol | Start s | End s | Msgs | Content |\n|---|---|---|---|---|---|---|");
            foreach (var p in a.Phases.Take(maxRows))
                sb.AppendLine($"| {p.Index} | {p.Name} | {p.Protocol} | {p.StartMs / 1000:F3} | {p.EndMs / 1000:F3} | {p.Transactions} | {p.Summary} |");
            if (a.Phases.Count > maxRows) sb.AppendLine($"| … | {a.Phases.Count - maxRows} more | | | | | |");
            sb.AppendLine();
        }
        if (a.Switches.Count > 0)
        {
            sb.AppendLine("### Protocol switches\n");
            foreach (var s in a.Switches.Take(40)) sb.AppendLine($"- {s.AtMs / 1000:F3} s (line {s.Line}): {s.From} → {s.To}");
            sb.AppendLine();
        }

        if (a.Transactions.Count > 0)
        {
            sb.AppendLine("### Diagnostic transactions (ISO-TP reassembled)\n");
            sb.AppendLine("| # | t (s) | Line | Proto | Service | Request | Response | Latency ms | Total ms | 0x78 |\n|---|---|---|---|---|---|---|---|---|---|");
            var rows = a.Transactions.Where(t => t.Request[0] != 0x36).ToList();
            foreach (var t in rows.Take(maxRows))
                sb.AppendLine($"| {t.Index} | {t.RequestMs / 1000:F3} | {t.RequestLine} | {t.Protocol} | {t.Service} | `{Trim(t.Request)}` | {(t.Response == null ? "_" + t.Note + "_" : $"`{Trim(t.Response)}`")}{(t.Nrc is byte n ? $" **NRC 0x{n:X2} {t.NrcText}**" : "")} | {t.LatencyMs:F1} | {t.TotalMs:F1} | {t.PendingCount} |");
            if (rows.Count > maxRows) sb.AppendLine($"\n_{rows.Count - maxRows} more transactions in the JSON report._");
            int td = a.Transactions.Count(t => t.Request[0] == 0x36);
            if (td > 0) sb.AppendLine($"\n_{td} TransferData (0x36) transactions summarised under Programming._");
            sb.AppendLine();
        }

        if (a.NrcEvents.Count > 0)
        {
            sb.AppendLine("### Negative / pending responses\n\n| t (s) | Line | Service | NRC | Context |\n|---|---|---|---|---|");
            foreach (var g in a.NrcEvents.Take(maxRows))
                sb.AppendLine($"| {g.AtMs / 1000:F3} | {g.Line} | {g.Service:X2} | 0x{g.Nrc:X2} {g.Name} | {g.Context} |");
            sb.AppendLine();
        }

        if (a.ObservedIdentity.Count > 0)
        {
            sb.AppendLine("### Identification data observed\n\n| Request | Response data |\n|---|---|");
            foreach (var kv in a.ObservedIdentity) sb.AppendLine($"| {kv.Key} | `{kv.Value}` |");
            sb.AppendLine();
        }
        if (a.DtcObservations.Count > 0)
        {
            sb.AppendLine("### DTC responses observed\n");
            foreach (var d in a.DtcObservations) sb.AppendLine($"- {d}");
            sb.AppendLine();
        }

        if (a.CcpTransactions.Count > 0)
        {
            sb.AppendLine("### CCP\n");
            var byCmd = a.CcpTransactions.GroupBy(t => Ccp.CommandName(t.Cmd)).Select(g => $"{g.Key}×{g.Count()}");
            sb.AppendLine($"Commands: {string.Join(", ", byCmd)}\n");
            sb.AppendLine("First commands (session set-up):\n\n| # | t (s) | Line | CRO | Decoded | DTO | ms | Issue |\n|---|---|---|---|---|---|---|---|");
            foreach (var t in a.CcpTransactions.Where(t => t.Cmd != Ccp.Upload).Take(30))
                sb.AppendLine($"| {t.Index} | {t.CroMs / 1000:F3} | {t.CroLine} | `{Hex.FormatCcpRedacted(t.Cmd, t.Cro, false)}` | {t.Description} | `{(t.Dto != null ? Hex.FormatCcpRedacted(t.Cmd, t.Dto, true) : "—")}` | {t.LatencyMs:F2} | {t.Issue} |");
            var issues = a.CcpTransactions.Where(t => t.Issue != null).ToList();
            sb.AppendLine($"\nTransactions with issues: {issues.Count}");
            foreach (var t in issues.Take(30)) sb.AppendLine($"- line {t.CroLine}: {t.Description} — {t.Issue}");
            sb.AppendLine();
        }

        if (a.CcpRead is { } r && r.UploadCount + r.ShortUpCount > 0)
        {
            sb.AppendLine("### CCP memory read reconstruction\n\n| Item | Value |\n|---|---|");
            sb.AppendLine($"| Address byte order | {r.AddressOrder} — INFERRED ({r.AddressOrderReason}) |");
            sb.AppendLine($"| Address range read | 0x{r.MinAddress:X8} – 0x{r.MaxAddressExclusive - 1:X8} |");
            sb.AppendLine($"| Region base | 0x{r.BaseAddress:X8} — INFERRED ({r.BaseReason}) |");
            sb.AppendLine($"| UPLOAD / SHORT_UP | {r.UploadCount:N0} / {r.ShortUpCount:N0}; sizes {string.Join(", ", r.UploadSizes.Select(kv => $"{kv.Key} B×{kv.Value:N0}"))} |");
            sb.AppendLine($"| Bytes captured | {r.BytesCaptured:N0} (unique {r.UniqueBytes:N0}, duplicate {r.DuplicateBytes:N0}, conflicting {r.ConflictingBytes:N0}) |");
            sb.AppendLine($"| Region (INFERRED) | {r.RegionName} — {r.RegionReason} |");
            sb.AppendLine($"| Coverage of {r.RegionName} 0x{r.ExpectedSize:X} | {r.CoveragePercent:F3} % |");
            sb.AppendLine($"| Lost replies / errors / counter jumps / retransmissions | {r.LostReplies} / {r.ErrorReplies} / {r.CounterJumps} / {r.Retransmissions} |");
            sb.AppendLine($"| Out-of-order chunks | {r.OutOfOrderChunks} |");
            sb.AppendLine($"| Throughput | {r.BytesPerSecond / 1024:F2} KiB/s over {(r.LastUploadMs - r.FirstUploadMs) / 1000:F1} s |");
            if (r.ReferenceMatches is long m) sb.AppendLine($"| Reference BIN | {m:N0} bytes match, {r.ReferenceMismatches:N0} differ — {r.ReferenceNote} |");
            if (r.StationAddress is ushort st) sb.AppendLine($"| Station address | 0x{st:X4} |");
            foreach (var s in r.SecurityObservations.Take(6)) sb.AppendLine($"| Security | {s} |");
            sb.AppendLine();
            if (r.MissingRanges.Count > 0)
            {
                sb.AppendLine("Missing ranges (not present in capture):\n");
                foreach (var (s, l) in r.MissingRanges.Take(40)) sb.AppendLine($"- 0x{s:X8} – 0x{s + l - 1:X8} ({l:N0} B)");
                if (r.MissingRanges.Count > 40) sb.AppendLine($"- … {r.MissingRanges.Count - 40} more");
                sb.AppendLine();
            }
            if (r.ReferenceDiffs.Count > 0)
            {
                sb.AppendLine("Differences vs reference (captured bytes only):\n");
                foreach (var d in r.ReferenceDiffs.Take(30)) sb.AppendLine($"- offset 0x{d.Start:X6}, {d.Length} B");
                sb.AppendLine();
            }
        }

        if (a.Programming is { } pg)
        {
            sb.AppendLine("### Programming flow (KWP2000)\n\n```");
            foreach (var s in pg.Steps.Take(300)) sb.AppendLine(s);
            sb.AppendLine("```\n");
            foreach (var s in pg.Segments)
                sb.AppendLine($"- Download line {s.RequestLine}: `{Hex.Format(s.RequestDownload)}` — {s.Interpretation}; addr {(s.Address is uint ad ? $"0x{ad:X}" : "?")}, size {s.Size:N0}, fmt 0x{s.DataFormat:X2}; " +
                              $"{s.Blocks} blocks ({s.FailedBlocks} failed), {s.Data.Count:N0} B transferred, max block {s.MaxBlockLength}, {s.BytesPerSecond / 1024:F2} KiB/s, exit {(s.ExitPositive ? "positive" : "NOT positive")}. {s.ReferenceNote}");
            if (pg.Problems.Count > 0) { sb.AppendLine("\nProblems:\n"); foreach (var p in pg.Problems.Take(60)) sb.AppendLine($"- {p}"); }
            sb.AppendLine($"\nTransfer completed with positive exit on all segments: **{(pg.TransferCompletedOk ? "yes" : "no")}** — note this alone does not prove the flash content is correct; read-back verification is required.\n");
        }

        if (a.Timing.Count > 0)
        {
            sb.AppendLine("### Timing\n\n| Measure | n | min ms | avg ms | max ms |\n|---|---|---|---|---|");
            foreach (var t in a.Timing) sb.AppendLine($"| {t.Name} | {t.Count:N0} | {t.MinMs:F2} | {t.AvgMs:F2} | {t.MaxMs:F2} |");
            sb.AppendLine();
        }

        if (a.Unknown.Count > 0 || f.UnparsedCount > 0)
        {
            sb.AppendLine("### Unknown / unclassified traffic\n");
            foreach (var u in a.Unknown.Take(60)) sb.AppendLine($"- 0x{u.Id:X3} ×{u.Count} (first line {u.FirstLine}): `{u.Sample}` — {u.Reason}");
            foreach (var (l, t) in f.UnparsedSamples.Take(10)) sb.AppendLine($"- unparsed line {l}: `{t}`");
            sb.AppendLine();
        }

        sb.AppendLine("### Findings\n\n| Key | Value | Status | Source |\n|---|---|---|---|");
        foreach (var x in a.Findings) sb.AppendLine($"| {x.Key} | {x.Value} | {EvidenceText.Label(x.Status)} | {x.Source} |");
        return sb.ToString();

        static string Trim(byte[] b) => b.Length > 0 && b[0] is 0x27 or 0x67 ? Hex.FormatRedacted(b) : b.Length > 24 ? Hex.Format(b.AsSpan(0, 24)) + $" … ({b.Length} B)" : Hex.Format(b);
    }

    public static object ToJsonModel(CaptureAnalysis a) => new
    {
        file = a.SourceName,
        format = a.File.Format,
        frames = a.File.Frames.Count,
        unparsed = a.File.UnparsedCount,
        durationMs = a.File.DurationMs,
        timestampUnit = a.File.TimestampUnit,
        bitrate = a.File.HeaderBitrate ?? a.InferredBitrate,
        padding = a.IsoTpPadding,
        ids = a.Ids,
        channels = a.Channels.Select(c => new { tx = $"0x{c.tester:X3}", rx = $"0x{c.ecu:X3}", c.protocol, c.messages }),
        phases = a.Phases,
        switches = a.Switches,
        transactions = a.Transactions.Select(t => new
        {
            t.Index, t.Protocol, tx = $"0x{t.TxId:X3}", rx = $"0x{t.RxId:X3}", t.RequestMs, t.RequestLine,
            request = Hex.FormatRedacted(t.Request), response = t.Response != null ? Hex.FormatRedacted(t.Response) : null,
            t.LatencyMs, t.TotalMs, t.Positive, t.Nrc, t.NrcText, t.PendingCount, t.Service, t.Note,
        }),
        ccpSummary = a.CcpTransactions.GroupBy(t => Ccp.CommandName(t.Cmd)).ToDictionary(g => g.Key, g => g.Count()),
        ccpIssues = a.CcpTransactions.Where(t => t.Issue != null).Take(500).Select(t => new { t.CroLine, cro = Hex.FormatCcpRedacted(t.Cmd, t.Cro, false), t.Issue }),
        ccpRead = a.CcpRead == null ? null : new
        {
            order = a.CcpRead.AddressOrder.ToString(), a.CcpRead.AddressOrderReason, min = $"0x{a.CcpRead.MinAddress:X8}",
            max = $"0x{a.CcpRead.MaxAddressExclusive:X8}", region = a.CcpRead.RegionName, a.CcpRead.RegionReason, baseAddress = $"0x{a.CcpRead.BaseAddress:X8}", a.CcpRead.BaseReason,
            a.CcpRead.UploadCount, a.CcpRead.ShortUpCount, a.CcpRead.BytesCaptured, a.CcpRead.UniqueBytes, a.CcpRead.DuplicateBytes,
            a.CcpRead.ConflictingBytes, a.CcpRead.CoveragePercent, a.CcpRead.LostReplies, a.CcpRead.ErrorReplies, a.CcpRead.CounterJumps,
            a.CcpRead.Retransmissions, a.CcpRead.BytesPerSecond, missing = a.CcpRead.MissingRanges.Select(m => new { start = $"0x{m.start:X8}", m.length }),
            a.CcpRead.ReferenceMatches, a.CcpRead.ReferenceMismatches, a.CcpRead.ReferenceNote,
        },
        programming = a.Programming == null ? null : new
        {
            a.Programming.Steps, a.Programming.Sessions, a.Programming.Security, a.Programming.Routines, a.Programming.Resets,
            a.Programming.Problems, a.Programming.Nrc37RetryDelayMs, a.Programming.TransferCompletedOk,
            segments = a.Programming.Segments.Select(s => new
            {
                request = Hex.Format(s.RequestDownload), s.Interpretation, s.Address, s.Size, s.DataFormat, s.MaxBlockLength,
                s.Blocks, s.FailedBlocks, transferred = s.Data.Count, s.ExitPositive, s.BytesPerSecond, s.ReferenceNote,
            }),
        },
        nrcEvents = a.NrcEvents,
        identity = a.ObservedIdentity,
        dtc = a.DtcObservations,
        timing = a.Timing,
        unknown = a.Unknown,
        findings = a.Findings.Select(x => new { x.Key, x.Value, status = EvidenceText.Label(x.Status), x.Source }),
    };

    public static string ToJson(CaptureAnalysis a) => JsonSerializer.Serialize(ToJsonModel(a), new JsonSerializerOptions { WriteIndented = true });
}

/// <summary>
/// Accumulates findings from every capture ever imported (cumulative analysis). A key holds all distinct values
/// seen, the strongest status, and every source. Conflicting values are surfaced, never overwritten.
/// </summary>
public sealed class EvidenceStore
{
    public sealed class Entry
    {
        public string Key { get; set; } = "";
        public List<string> Values { get; set; } = new();
        public string Status { get; set; } = "UNKNOWN";
        public List<string> Sources { get; set; } = new();
        public bool Conflict => Values.Count > 1 && !Key.StartsWith("programming.") && !Key.StartsWith("request.") && !Key.StartsWith("isotp.flowControl");
    }

    public Dictionary<string, Entry> Entries { get; set; } = new();
    public List<string> ImportedCaptures { get; set; } = new();

    public static EvidenceStore Load(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<EvidenceStore>(File.ReadAllText(path)) ?? new() : new();

    public void Save(string path) =>
        File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));

    public void Merge(CaptureAnalysis a)
    {
        if (!ImportedCaptures.Contains(a.SourceName)) ImportedCaptures.Add(a.SourceName);
        foreach (var f in a.Findings)
        {
            if (!Entries.TryGetValue(f.Key, out var e)) Entries[f.Key] = e = new Entry { Key = f.Key, Status = EvidenceText.Label(f.Status) };
            if (!e.Values.Contains(f.Value)) e.Values.Add(f.Value);
            if (!e.Sources.Contains(f.Source)) e.Sources.Add(f.Source);
            if (Rank(f.Status) > Rank(EvidenceText.Parse(e.Status))) e.Status = EvidenceText.Label(f.Status);
        }
    }

    private static int Rank(EvidenceStatus s) => s switch
    {
        EvidenceStatus.Verified => 3, EvidenceStatus.Inferred => 2, EvidenceStatus.TestRequired => 1, _ => 0,
    };

    public string? Value(string key) => Entries.TryGetValue(key, out var e) && e.Values.Count == 1 ? e.Values[0] : null;
    public bool IsVerified(string key) => Entries.TryGetValue(key, out var e) && e.Status == "VERIFIED" && !e.Conflict;
}
