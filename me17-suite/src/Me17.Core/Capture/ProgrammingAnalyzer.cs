using Me17.Core.Binary;
using Me17.Core.Engine;
using Me17.Core.Evidence;
using Me17.Core.Protocols.Kwp2000;

namespace Me17.Core.Capture;

public sealed class DownloadSegment
{
    public int RequestLine { get; set; }
    public double StartMs { get; set; }
    public double EndMs { get; set; }
    public byte[] RequestDownload { get; set; } = Array.Empty<byte>();
    public byte[]? RequestDownloadResponse { get; set; }
    public uint? Address { get; set; }
    public byte? DataFormat { get; set; }
    public uint? Size { get; set; }
    public string Interpretation { get; set; } = "";
    public int? MaxBlockLength { get; set; }
    public int Blocks { get; set; }
    public int FailedBlocks { get; set; }
    public bool BlockCounterDetected { get; set; }
    public List<int> BlockSizes { get; } = new();
    public List<byte> Data { get; } = new();
    public bool ExitPositive { get; set; }
    public byte[]? ExitResponse { get; set; }
    public long? ReferenceOffset { get; set; }
    public string? ReferenceNote { get; set; }
    public double BytesPerSecond => EndMs > StartMs ? Data.Count / ((EndMs - StartMs) / 1000.0) : 0;
    public bool SizeComplete => Size is uint s && Data.Count == s;
}

public sealed class ProgrammingAnalysis
{
    public List<string> Steps { get; } = new();
    public List<string> Sessions { get; } = new();
    public List<string> Security { get; } = new();
    public List<string> Routines { get; } = new();
    public List<DownloadSegment> Segments { get; } = new();
    public List<string> Resets { get; } = new();
    public List<string> Problems { get; } = new();
    public List<string> VerificationSteps { get; } = new();
    public double? Nrc37RetryDelayMs { get; set; }
    public bool TransferCompletedOk => Segments.Count > 0 && Segments.All(s => s.ExitPositive && s.FailedBlocks == 0);
}

/// <summary>
/// Reconstructs the KWP2000 programming flow from captured transactions. Seeds/keys are recorded only as raw
/// lengths: the tool never derives an authentication algorithm from traffic.
/// </summary>
public static class ProgrammingAnalyzer
{
    public static ProgrammingAnalysis? Analyze(List<DiagTransaction> tx, byte[]? reference)
    {
        var kwp = tx.Where(t => t.Protocol is "KWP2000" or "UDS").ToList();
        if (!kwp.Any(t => t.Request[0] is 0x34 or 0x36 or 0x37 or 0x27 or 0x31 || (t.Request[0] == 0x10 && t.Request.Length > 1 && t.Request[1] != 0x81)))
            return null;
        var p = new ProgrammingAnalysis();
        DownloadSegment? seg = null;
        double? last37Nrc = null;
        int transferRun = 0;
        void FlushRun() { if (transferRun > 0) { p.Steps.Add($"   … TransferData ×{transferRun}"); transferRun = 0; } }

        foreach (var t in kwp)
        {
            byte sid = t.Request[0];
            string rsp = t.Response == null ? "no response" : t.Positive ? "OK" : $"NRC 0x{t.Nrc:X2} {t.NrcText}";
            if (sid == 0x36) { transferRun++; }
            else { FlushRun(); p.Steps.Add($"{t.RequestMs / 1000,9:F3}s  {(t.Request[0] == 0x27 ? Hex.FormatRedacted(t.Request) : Hex.Format(t.Request.AsSpan(0, Math.Min(10, t.Request.Length))) + (t.Request.Length > 10 ? " …" : ""))}  [{t.Service}] → {rsp}{(t.PendingCount > 0 ? $" after {t.PendingCount}× pending, {t.TotalMs:F0} ms" : "")}"); }

            if (t.Nrc is byte nrc && nrc is 0x37 or 0x72 or 0x22 or 0x24 or 0x33 or 0x35 or 0x36 or 0x31 or 0x73 or 0x71)
                p.Problems.Add($"line {t.RequestLine}: {t.Service} → NRC 0x{nrc:X2} {t.NrcText}");
            if (t.Response == null) p.Problems.Add($"line {t.RequestLine}: {t.Service} — {t.Note}");

            switch (sid)
            {
                case 0x10:
                    p.Sessions.Add($"10 {(t.Request.Length > 1 ? t.Request[1].ToString("X2") : "")} → {rsp}");
                    break;
                case 0x27:
                {
                    byte lvl = t.Request.Length > 1 ? t.Request[1] : (byte)0;
                    if (t.Nrc == 0x37) last37Nrc = t.ResponseMs;
                    else if (lvl % 2 == 1 && last37Nrc is double t37 && p.Nrc37RetryDelayMs == null) p.Nrc37RetryDelayMs = t.RequestMs - t37;
                    p.Security.Add(lvl % 2 == 1
                        ? $"27 {lvl:X2} request seed → {rsp}{(t.Positive && t.Response!.Length > 2 ? $", seed length {t.Response.Length - 2} B" : "")}"
                        : $"27 {lvl:X2} send key (length {t.Request.Length - 2} B) → {rsp}");
                    break;
                }
                case 0x31:
                    p.Routines.Add($"31 {Hex.Format(t.Request.AsSpan(1, Math.Min(6, t.Request.Length - 1)))} → {rsp}{(t.Positive ? "  data " + Hex.Format(t.Response!.AsSpan(1)) : "")}");
                    if (seg != null && seg.ExitPositive) p.VerificationSteps.Add($"Routine after transfer: 31 {Hex.Format(t.Request.AsSpan(1))} → {rsp}");
                    break;
                case 0x33:
                    p.Routines.Add($"33 {Hex.Format(t.Request.AsSpan(1))} (results) → {rsp}");
                    break;
                case 0x34:
                    seg = new DownloadSegment { RequestLine = t.RequestLine, StartMs = t.RequestMs, RequestDownload = t.Request, RequestDownloadResponse = t.Response };
                    ParseDownload(seg, t.Request);
                    if (t.Positive && t.Response!.Length >= 2)
                        seg.MaxBlockLength = t.Response.Length == 2 ? t.Response[1] : (t.Response[1] << 8) | t.Response[2];
                    p.Segments.Add(seg);
                    break;
                case 0x36:
                    if (seg == null) { p.Problems.Add($"line {t.RequestLine}: TransferData without RequestDownload"); break; }
                    seg.Blocks++;
                    seg.EndMs = t.ResponseMs ?? t.RequestMs;
                    if (!t.Positive) { seg.FailedBlocks++; break; }
                    seg.BlockSizes.Add(t.Request.Length - 1);
                    seg.Data.AddRange(t.Request.AsSpan(1).ToArray());
                    break;
                case 0x37:
                    if (seg != null) { seg.ExitPositive = t.Positive; seg.ExitResponse = t.Response; seg.EndMs = t.ResponseMs ?? t.RequestMs; }
                    break;
                case 0x11:
                    p.Resets.Add($"11 {(t.Request.Length > 1 ? t.Request[1].ToString("X2") : "")} → {rsp}");
                    break;
            }
        }
        FlushRun();

        foreach (var s in p.Segments)
        {
            DetectBlockCounter(s, kwp);
            if (s.Size is uint sz && s.Data.Count != sz)
                p.Problems.Add($"Download @{(s.Address is uint a ? $"0x{a:X}" : "?")}: requested {sz:N0} B, transferred {s.Data.Count:N0} B");
            if (!s.ExitPositive) p.Problems.Add($"Download @{(s.Address is uint a2 ? $"0x{a2:X}" : "?")}: RequestTransferExit not positive / not captured");
            if (reference != null && s.Data.Count >= 32)
            {
                var hits = BinaryAnalyzer.FindAll(reference, s.Data.Take(64).ToArray(), 3);
                if (hits.Count == 1)
                {
                    s.ReferenceOffset = hits[0];
                    int n = Math.Min(s.Data.Count, reference.Length - hits[0]);
                    int diff = 0;
                    for (int i = 0; i < n; i++) if (reference[hits[0] + i] != s.Data[i]) diff++;
                    s.ReferenceNote = $"found at reference offset 0x{hits[0]:X}; {diff} of {n} bytes differ";
                }
                else s.ReferenceNote = hits.Count == 0
                    ? $"payload not found in reference (data format 0x{s.DataFormat:X2} may mean compressed/encrypted)"
                    : "payload start is ambiguous in reference";
            }
        }
        return p;
    }

    private static void ParseDownload(DownloadSegment s, byte[] r)
    {
        // KWP2000 (ISO 14230-3): 34 memAddr(3) dataFormatId(1) uncompressedMemSize(3)
        if (r.Length == 8)
        {
            s.Address = (uint)(r[1] << 16 | r[2] << 8 | r[3]); s.DataFormat = r[4]; s.Size = (uint)(r[5] << 16 | r[6] << 8 | r[7]);
            s.Interpretation = "KWP2000 34 addr24 fmt size24 (INFERRED layout)";
        }
        else if (r.Length == 10)
        {
            s.Address = (uint)(r[1] << 24 | r[2] << 16 | r[3] << 8 | r[4]); s.DataFormat = r[5];
            s.Size = (uint)(r[6] << 24 | r[7] << 16 | r[8] << 8 | r[9]);
            s.Interpretation = "34 addr32 fmt size32 (INFERRED layout)";
        }
        else if (r.Length >= 3 && (r[2] >> 4) + (r[2] & 0xF) == r.Length - 3)
        {
            // UDS: 34 dataFormat addrAndLenFormat addr size
            int al = r[2] & 0xF, ll = r[2] >> 4;
            uint a = 0, z = 0;
            for (int i = 0; i < al; i++) a = a << 8 | r[3 + i];
            for (int i = 0; i < ll; i++) z = z << 8 | r[3 + al + i];
            s.Address = a; s.Size = z; s.DataFormat = r[1];
            s.Interpretation = "UDS-style 34 fmt ALFID addr size (INFERRED layout)";
        }
        else s.Interpretation = $"unrecognised RequestDownload layout ({r.Length} bytes) — raw: {Hex.Format(r)}";
    }

    private static void DetectBlockCounter(DownloadSegment s, List<DiagTransaction> kwp)
    {
        var blocks = kwp.Where(t => t.Request[0] == 0x36 && t.RequestLine > s.RequestLine && t.RequestMs <= s.EndMs + 1 && t.Request.Length > 2).ToList();
        if (blocks.Count < 3) return;
        int inc = 0;
        for (int i = 1; i < blocks.Count; i++) if (blocks[i].Request[1] == (byte)(blocks[i - 1].Request[1] + 1)) inc++;
        if (inc >= (blocks.Count - 1) * 0.9 && (s.Size is not uint sz || s.Data.Count != sz))
        {
            s.BlockCounterDetected = true;
            s.Data.Clear(); s.BlockSizes.Clear();
            foreach (var b in blocks.Where(b => b.Positive)) { s.Data.AddRange(b.Request.AsSpan(2).ToArray()); s.BlockSizes.Add(b.Request.Length - 2); }
        }
    }

    public static void AddFindings(CaptureAnalysis a, string src)
    {
        var p = a.Programming!;
        foreach (var s in p.Sessions.Distinct())
            a.Findings.Add(new Finding("programming.session", s, EvidenceStatus.Verified, $"{src}: StartDiagnosticSession observed"));
        if (p.Security.Count > 0)
            a.Findings.Add(new Finding("programming.securityAccess", string.Join(" | ", p.Security.Distinct().Take(6)), EvidenceStatus.Verified,
                $"{src}: SecurityAccess exchange observed (algorithm not derivable from traffic — authorised key provider required)"));
        if (p.Nrc37RetryDelayMs is double d)
            a.Findings.Add(new Finding("programming.nrc37RetryDelayMs", d.ToString("F0"), EvidenceStatus.Verified, $"{src}: delay between NRC 0x37 and next seed request"));
        foreach (var s in p.Segments)
        {
            a.Findings.Add(new Finding("programming.requestDownload", $"{Hex.Format(s.RequestDownload)} → {(s.RequestDownloadResponse != null ? Hex.Format(s.RequestDownloadResponse) : "no response")}",
                EvidenceStatus.Verified, $"{src} line {s.RequestLine}: {s.Interpretation}; addr {(s.Address is uint ad ? $"0x{ad:X}" : "?")}, size {s.Size:N0}, fmt 0x{s.DataFormat:X2}"));
            a.Findings.Add(new Finding("programming.transfer", $"{s.Blocks} blocks, {s.Data.Count:N0} B, {s.BytesPerSecond / 1024:F2} KiB/s, exit {(s.ExitPositive ? "positive" : "NOT positive")}",
                s.ExitPositive && s.FailedBlocks == 0 ? EvidenceStatus.Verified : EvidenceStatus.TestRequired,
                $"{src}: max block length {s.MaxBlockLength?.ToString() ?? "?"}{(s.BlockCounterDetected ? ", block counter byte present" : "")}; {s.ReferenceNote}"));
        }
        foreach (var r in p.Routines.Distinct().Take(10))
            a.Findings.Add(new Finding("programming.routine", r, EvidenceStatus.Verified, $"{src}"));
    }
}
