using Me17.Core.Binary;
using Me17.Core.Engine;
using Me17.Core.Evidence;
using Me17.Core.Memory;
using Me17.Core.Protocols.Ccp;

namespace Me17.Core.Capture;

public sealed class CcpReconstruction
{
    public ByteOrder AddressOrder { get; set; }
    public string AddressOrderReason { get; set; } = "";
    public uint MinAddress { get; set; }
    public uint MaxAddressExclusive { get; set; }
    public uint BaseAddress { get; set; }
    public string BaseReason { get; set; } = "";
    public int UploadCount { get; set; }
    public int ShortUpCount { get; set; }
    public Dictionary<int, int> UploadSizes { get; } = new();
    public long BytesCaptured { get; set; }
    public long UniqueBytes { get; set; }
    public long DuplicateBytes { get; set; }
    public long ConflictingBytes { get; set; }
    public int OutOfOrderChunks { get; set; }
    public int LostReplies { get; set; }
    public int ErrorReplies { get; set; }
    public int CounterJumps { get; set; }
    public int Retransmissions { get; set; }
    public double FirstUploadMs { get; set; }
    public double LastUploadMs { get; set; }
    public double BytesPerSecond { get; set; }
    public long ExpectedSize { get; set; }
    public byte? SeedResource { get; set; }
    /// <summary>Region the read was matched to (INFERRED: chosen by size, never by address).</summary>
    public string RegionName { get; set; } = "PFLASH";
    public string RegionReason { get; set; } = "";
    public double CoveragePercent { get; set; }
    public List<(uint start, uint length)> MissingRanges { get; } = new();
    public List<(uint start, uint length)> OutsideRegion { get; } = new();
    public MemoryImage? Image { get; set; }
    public long? ReferenceMatches { get; set; }
    public long? ReferenceMismatches { get; set; }
    public List<DiffRange> ReferenceDiffs { get; } = new();
    public long? ReferenceOffsetForBase { get; set; }
    public string? ReferenceNote { get; set; }
    public ushort? StationAddress { get; set; }
    public string? CcpVersion { get; set; }
    public List<string> SecurityObservations { get; } = new();
    public List<string> OtherCommands { get; } = new();
    public long DnloadBytes { get; set; }
}

public static class CcpAnalyzer
{
    public static List<CcpTransaction> Decode(CaptureFile cap, uint cro, uint dto)
    {
        var list = new List<CcpTransaction>();
        (int idx, double t, int line, byte[] d, string? issue)? pending = null;
        byte? lastCtr = null; byte[]? lastCro = null;
        int n = 0;
        var order = ByteOrder.BigEndian; // descriptions only; reconstruction picks the real order
        for (int i = 0; i < cap.Frames.Count; i++)
        {
            var f = cap.Frames[i];
            if (f.Id == cro && f.Dlc >= 2)
            {
                if (pending is { } p)
                    list.Add(new CcpTransaction(n++, p.t, p.line, p.d[0], p.d[1], p.d, null, null, null, Ccp.DescribeCro(p.d, order), Join(p.issue, "no DTO reply captured")));
                string? issue = null;
                if (lastCro != null && f.Data.AsSpan().SequenceEqual(lastCro)) issue = "retransmission (identical CRO)";
                else if (lastCtr is byte lc && f.Data[1] != (byte)(lc + 1) && f.Data[0] != Ccp.Connect) issue = $"counter jump {lc:X2}→{f.Data[1]:X2}";
                lastCtr = f.Data[1]; lastCro = f.Data;
                pending = (n, f.TimestampMs, cap.Lines[i], f.Data, issue);
            }
            else if (f.Id == dto && f.Dlc >= 3 && f.Data[0] == Ccp.PidCrm)
            {
                if (pending is not { } p)
                {
                    list.Add(new CcpTransaction(n++, f.TimestampMs, cap.Lines[i], 0, f.Data[2], Array.Empty<byte>(), f.Data, null, f.Data[1], "unsolicited CRM", "DTO without CRO"));
                    continue;
                }
                string? issue = p.issue;
                if (f.Data[2] != p.d[1]) issue = Join(issue, $"DTO counter {f.Data[2]:X2} ≠ CRO counter {p.d[1]:X2}");
                if (f.Data[1] != 0) issue = Join(issue, "error: " + Ccp.ErrorName(f.Data[1]));
                list.Add(new CcpTransaction(n++, p.t, p.line, p.d[0], p.d[1], p.d, f.Data, f.TimestampMs - p.t, f.Data[1], Ccp.DescribeCro(p.d, order), issue));
                pending = null;
            }
        }
        if (pending is { } last)
            list.Add(new CcpTransaction(n++, last.t, last.line, last.d[0], last.d[1], last.d, null, null, null, Ccp.DescribeCro(last.d, order), Join(last.issue, "no DTO reply captured")));
        return list;
    }

    private static string Join(string? a, string b) => a == null ? b : a + "; " + b;

    public static CcpReconstruction Reconstruct(CaptureFile cap, List<CcpTransaction> tx, byte[]? reference, long expectedSize) =>
        Reconstruct(cap, tx, reference, new[] { ("PFLASH", expectedSize) });

    /// <summary>
    /// <paramref name="regions"/> are the candidate regions (name, size) of the ECU profile. The region is chosen by the
    /// size of the captured span (and the reference BIN size, if one is given) — logical CCP addresses are never mapped
    /// to physical regions here, so the choice is INFERRED.
    /// </summary>
    public static CcpReconstruction Reconstruct(CaptureFile cap, List<CcpTransaction> tx, byte[]? reference, IReadOnlyList<(string name, long size)> regions)
    {
        var r = new CcpReconstruction { ExpectedSize = regions.Count > 0 ? regions[0].size : 0, RegionName = regions.Count > 0 ? regions[0].name : "PFLASH" };
        long expectedSize = r.ExpectedSize;
        foreach (var t in tx)
        {
            if (t.Issue?.StartsWith("retransmission") == true) r.Retransmissions++;
            if (t.Issue?.Contains("counter jump") == true) r.CounterJumps++;
            if (t.Dto == null) r.LostReplies++;
            else if (t.Err is byte e && e != 0) r.ErrorReplies++;
            if (t.Cmd == Ccp.GetSeed && t.Cro.Length > 2) r.SeedResource ??= t.Cro[2];
            if (t.Cmd == Ccp.Connect && t.Cro.Length >= 4) r.StationAddress = (ushort)(t.Cro[2] | t.Cro[3] << 8);
            else if (t.Cmd == Ccp.GetCcpVersion && t.Dto is { Length: >= 5 } dv) r.CcpVersion = $"{dv[3]}.{dv[4]}";
            else if (t.Cmd == Ccp.GetSeed)
                r.SecurityObservations.Add($"GET_SEED resource 0x{(t.Cro.Length > 2 ? t.Cro[2] : 0):X2} → " +
                    (t.Dto is { Length: >= 4 } ds ? $"protected={ds[3] != 0}, seed {ds.Length - 4} bytes (value not recorded)" : "no reply"));
            else if (t.Cmd == Ccp.Unlock)
                r.SecurityObservations.Add($"UNLOCK key length {t.Cro.Length - 2} → " + (t.Dto is { Length: >= 4 } du ? $"{Ccp.ErrorName(du[1])}, privilege 0x{du[3]:X2}" : "no reply"));
            else if (t.Cmd is not (Ccp.SetMta or Ccp.Upload or Ccp.ShortUp))
                r.OtherCommands.Add($"{Ccp.CommandName(t.Cmd)} ({Hex.Format(t.Cro)}) → {(t.Dto == null ? "no reply" : Ccp.ErrorName(t.Dto[1]))}");
        }

        (r.AddressOrder, r.AddressOrderReason) = InferOrder(tx);
        var chunks = Collect(tx, r.AddressOrder, r);
        if (chunks.Count == 0) { r.BaseReason = "no UPLOAD / SHORT_UP data in capture"; return r; }

        r.MinAddress = chunks.Min(c => c.addr);
        r.MaxAddressExclusive = chunks.Max(c => c.addr + (uint)c.data.Length);
        r.FirstUploadMs = chunks.Min(c => c.t);
        r.LastUploadMs = chunks.Max(c => c.t);
        r.BytesCaptured = chunks.Sum(c => (long)c.data.Length);
        double dur = (r.LastUploadMs - r.FirstUploadMs) / 1000.0;
        r.BytesPerSecond = dur > 0 ? r.BytesCaptured / dur : 0;

        // logical base of the region
        uint span = r.MaxAddressExclusive - r.MinAddress;
        var fit = regions.Where(g => g.size > 0 && reference != null && reference.Length == g.size && span <= g.size).ToList();
        if (fit.Count > 0) r.RegionReason = $"reference BIN size 0x{reference!.Length:X} equals the {fit[0].name} size";
        else
        {
            fit = regions.Where(g => g.size > 0 && span <= g.size).OrderBy(g => g.size).ToList();
            if (fit.Count > 0) r.RegionReason = $"smallest profile region that holds the captured span of 0x{span:X} bytes";
        }
        if (fit.Count > 0) { (r.RegionName, r.ExpectedSize) = fit[0]; expectedSize = r.ExpectedSize; }
        else r.RegionReason = $"captured span 0x{span:X} is larger than every profile region";
        if (expectedSize > 0 && span <= expectedSize)
        {
            uint aligned = (uint)(r.MinAddress - r.MinAddress % (uint)expectedSize);
            r.BaseAddress = r.MaxAddressExclusive - aligned <= expectedSize ? aligned : r.MinAddress;
            r.BaseReason = r.BaseAddress == r.MinAddress
                ? "lowest address read"
                : $"lowest address read (0x{r.MinAddress:X8}) aligned down to region size 0x{expectedSize:X}";
        }
        else { r.BaseAddress = r.MinAddress; r.BaseReason = "captured span exceeds the expected region size; base = lowest address"; }

        int size = (int)Math.Max(expectedSize, span);
        var image = new MemoryImage(r.RegionName, size) { Origin = cap.Path };
        var seen = new byte[size];
        int prevEnd = -1;
        foreach (var c in chunks)
        {
            long off = (long)c.addr - r.BaseAddress;
            if (off < 0 || off + c.data.Length > size) { r.OutsideRegion.Add((c.addr, (uint)c.data.Length)); continue; }
            if (prevEnd >= 0 && off < prevEnd && off + c.data.Length <= prevEnd) r.OutOfOrderChunks++;
            prevEnd = (int)(off + c.data.Length);
            for (int k = 0; k < c.data.Length; k++)
            {
                int o = (int)off + k;
                if (seen[o] > 0)
                {
                    r.DuplicateBytes++;
                    if (image.Data[o] != c.data[k]) r.ConflictingBytes++;
                }
                else r.UniqueBytes++;
                if (seen[o] < 255) seen[o]++;
                image.Data[o] = c.data[k];
                image.Source[o] = ByteSource.Capture;
            }
        }
        r.CoveragePercent = expectedSize > 0 ? Math.Round(Math.Min(r.UniqueBytes, expectedSize) * 100.0 / expectedSize, 4) : 0;
        foreach (var run in image.Runs().Where(x => x.src == ByteSource.Missing))
            r.MissingRanges.Add((r.BaseAddress + (uint)run.start, (uint)run.length));
        r.Image = image;

        if (reference != null) CompareReference(r, chunks, reference);
        return r;
    }

    private static (ByteOrder, string) InferOrder(List<CcpTransaction> tx)
    {
        int Score(ByteOrder o, out int cont, out int plaus)
        {
            cont = 0; plaus = 0;
            uint? mta = null;
            foreach (var t in tx)
            {
                if (t.Cmd == Ccp.SetMta && t.Cro.Length >= 8 && t.Cro[2] == 0)
                {
                    uint a = Ccp.ReadU32(t.Cro.AsSpan(4, 4), o);
                    if (mta == a) cont++;
                    if ((a >> 24) is 0x80 or 0xA0 or 0xAF or 0xD0 or 0xC0 or 0x8F or 0xB0 or 0xF0) plaus++;
                    mta = a;
                }
                else if (t.Cmd == Ccp.Upload && t.Cro.Length >= 3 && mta != null && t.Dto != null && t.Err == 0) mta += t.Cro[2];
                else if (t.Cmd == Ccp.ShortUp && t.Cro.Length >= 8)
                {
                    uint a = Ccp.ReadU32(t.Cro.AsSpan(4, 4), o);
                    if ((a >> 24) is 0x80 or 0xA0 or 0xAF or 0xD0 or 0xC0 or 0x8F or 0xB0 or 0xF0) plaus++;
                }
            }
            return cont * 4 + plaus;
        }
        int be = Score(ByteOrder.BigEndian, out var cb, out var pb), le = Score(ByteOrder.LittleEndian, out var cl, out var pl);
        if (be == 0 && le == 0) return (ByteOrder.BigEndian, "no SET_MTA/SHORT_UP addresses to test; CCP default (Motorola) assumed");
        var pick = be >= le ? ByteOrder.BigEndian : ByteOrder.LittleEndian;
        return (pick, $"big-endian: {cb} continuous SET_MTA re-syncs, {pb} TriCore-segment addresses; little-endian: {cl} / {pl}");
    }

    private static List<(uint addr, byte[] data, double t, int line)> Collect(List<CcpTransaction> tx, ByteOrder o, CcpReconstruction r)
    {
        var chunks = new List<(uint, byte[], double, int)>();
        uint? mta = null;
        foreach (var t in tx)
        {
            switch (t.Cmd)
            {
                case Ccp.SetMta when t.Cro.Length >= 8:
                    if (t.Cro[2] == 0) mta = t.Err == 0 && t.Dto != null ? Ccp.ReadU32(t.Cro.AsSpan(4, 4), o) : null;
                    break;
                case Ccp.Upload when t.Cro.Length >= 3:
                {
                    int sz = t.Cro[2];
                    r.UploadCount++;
                    r.UploadSizes[sz] = r.UploadSizes.GetValueOrDefault(sz) + 1;
                    if (t.Dto == null || t.Err != 0) { mta = null; break; } // MTA state unknown after a lost/failed upload
                    if (mta is uint m && t.Dto.Length >= 3 + sz)
                    {
                        chunks.Add((m, t.Dto.AsSpan(3, sz).ToArray(), t.CroMs, t.CroLine));
                        mta = m + (uint)sz;
                    }
                    break;
                }
                case Ccp.ShortUp when t.Cro.Length >= 8:
                {
                    r.ShortUpCount++;
                    int sz = t.Cro[2];
                    if (t.Dto != null && t.Err == 0 && t.Dto.Length >= 3 + sz)
                        chunks.Add((Ccp.ReadU32(t.Cro.AsSpan(4, 4), o), t.Dto.AsSpan(3, sz).ToArray(), t.CroMs, t.CroLine));
                    break;
                }
                case Ccp.Dnload or Ccp.Dnload6:
                    int dn = t.Cmd == Ccp.Dnload6 ? 6 : t.Cro.Length > 2 ? t.Cro[2] : 0;
                    r.DnloadBytes += dn;
                    if (mta is uint mm) mta = mm + (uint)dn;
                    break;
            }
        }
        return chunks;
    }

    private static void CompareReference(CcpReconstruction r, List<(uint addr, byte[] data, double t, int line)> chunks, byte[] reference)
    {
        var img = r.Image!;
        long Match(long baseOffset, out long mism)
        {
            long ok = 0; mism = 0;
            for (int i = 0; i < img.Size; i++)
            {
                if (img.Source[i] != ByteSource.Capture) continue;
                long ro = i + baseOffset;
                if (ro < 0 || ro >= reference.Length) { mism++; continue; }
                if (reference[ro] == img.Data[i]) ok++; else mism++;
            }
            return ok;
        }
        long okDirect = Match(0, out var misDirect);
        long chosen = 0;
        if (misDirect > (okDirect + misDirect) / 20)
        {
            // try to locate the captured data inside the reference by content
            var probe = LongestRun(img);
            if (probe.length >= 32)
            {
                var hits = BinaryAnalyzer.FindAll(reference, img.Data.AsSpan(probe.start, Math.Min(64, probe.length)).ToArray(), 4);
                if (hits.Count == 1)
                {
                    long cand = hits[0] - probe.start;
                    long ok2 = Match(cand, out var mis2);
                    if (ok2 > okDirect) { chosen = cand; okDirect = ok2; misDirect = mis2; r.ReferenceNote = $"captured data found in reference at file offset shift {cand:+#;-#;0}"; }
                }
            }
        }
        r.ReferenceOffsetForBase = chosen;
        r.ReferenceMatches = okDirect;
        r.ReferenceMismatches = misDirect;
        if (reference.Length == img.Size && chosen == 0)
        {
            var masked = (byte[])reference.Clone();
            for (int i = 0; i < img.Size; i++) if (img.Source[i] != ByteSource.Capture) masked[i] = img.Data[i];
            r.ReferenceDiffs.AddRange(BinaryCompare.Compare(img.Data, masked, 16, 200).Ranges);
        }
        r.ReferenceNote ??= reference.Length == img.Size ? "reference has region size; compared at identical offsets"
            : $"reference is {reference.Length} bytes, region is {img.Size} bytes";
    }

    private static (int start, int length) LongestRun(MemoryImage img)
    {
        (int s, int l) best = (0, 0);
        foreach (var run in img.Runs()) if (run.src == ByteSource.Capture && run.length > best.l) best = (run.start, run.length);
        return best;
    }

    public static void AddFindings(CaptureAnalysis a, string src)
    {
        var r = a.CcpRead;
        if (r == null) return;
        if (r.StationAddress is ushort st)
            a.Findings.Add(new Finding("ccp.stationAddress", $"0x{st:X4}", EvidenceStatus.Verified, $"{src}: CONNECT CRO"));
        if (r.CcpVersion != null)
            a.Findings.Add(new Finding("ccp.version", r.CcpVersion, EvidenceStatus.Verified, $"{src}: GET_CCP_VERSION reply"));
        a.Findings.Add(new Finding("ccp.addressByteOrder", r.AddressOrder.ToString(), EvidenceStatus.Inferred, $"{src}: {r.AddressOrderReason}"));
        a.Findings.Add(new Finding("ccp.seedKeyUsed", r.SecurityObservations.Count > 0 ? "yes" : "not observed",
            r.SecurityObservations.Count > 0 ? EvidenceStatus.Verified : EvidenceStatus.Inferred,
            $"{src}: " + (r.SecurityObservations.Count > 0 ? string.Join(" | ", r.SecurityObservations.Take(4)) : "no GET_SEED/UNLOCK in this capture")));
        if (r.SeedResource is byte sr)
            a.Findings.Add(new Finding("ccp.seedResource", $"0x{sr:X2}", EvidenceStatus.Verified, $"{src}: GET_SEED CRO"));
        if (r.UploadCount + r.ShortUpCount > 0)
        {
            a.Findings.Add(new Finding("ccp.uploadMethod", r.ShortUpCount > r.UploadCount ? "SHORT_UP" : "SET_MTA + UPLOAD",
                EvidenceStatus.Verified, $"{src}: {r.UploadCount} UPLOAD, {r.ShortUpCount} SHORT_UP; sizes " +
                string.Join(",", r.UploadSizes.Select(kv => $"{kv.Key}B×{kv.Value}"))));
            a.Findings.Add(new Finding("ccp.readAddressRange", $"0x{r.MinAddress:X8}–0x{r.MaxAddressExclusive - 1:X8}", EvidenceStatus.Verified,
                $"{src}: logical addresses used in SET_MTA/SHORT_UP (byte order {r.AddressOrder})"));
            a.Findings.Add(new Finding("ccp.readRegion", r.RegionName, EvidenceStatus.Inferred, $"{src}: {r.RegionReason}"));
            a.Findings.Add(new Finding($"ccp.{r.RegionName.ToLowerInvariant()}LogicalStart", $"0x{r.BaseAddress:X8}", EvidenceStatus.Inferred, $"{src}: {r.BaseReason}"));
            a.Findings.Add(new Finding("ccp.readBytes", $"{r.UniqueBytes:N0} unique", EvidenceStatus.Verified,
                $"{src}: {r.UniqueBytes:N0} unique bytes, {r.DuplicateBytes:N0} duplicate, {r.ConflictingBytes:N0} conflicting"));
            a.Findings.Add(new Finding("ccp.readCoverage", $"{r.CoveragePercent:F2} % of {r.RegionName} (0x{r.ExpectedSize:X})", EvidenceStatus.Inferred,
                $"{src}: region size from the profile; {r.RegionReason}"));
            a.Findings.Add(new Finding("ccp.readThroughput", $"{r.BytesPerSecond / 1024:F2} KiB/s", EvidenceStatus.Verified, $"{src}: {r.BytesCaptured:N0} B in {(r.LastUploadMs - r.FirstUploadMs) / 1000:F1} s"));
            if (r.ReferenceMatches is long m)
                a.Findings.Add(new Finding("ccp.referenceMatch", $"{m:N0} match / {r.ReferenceMismatches:N0} differ",
                    r.ReferenceMismatches == 0 ? EvidenceStatus.Verified : EvidenceStatus.Inferred, $"{src}: {r.ReferenceNote}"));
        }
    }
}
