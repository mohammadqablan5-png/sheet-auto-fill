using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Me17.Core.Engine;
using Me17.Core.Profiles;

namespace Me17.Core.Memory;

/// <summary>Where each byte of an image came from. Kept per byte so padding is never mistaken for read data.</summary>
public enum ByteSource : byte { Missing = 0, EcuRead = 1, Capture = 2, Reference = 3, Fill = 4, File = 5 }

/// <summary>A memory image of fixed size with per-byte provenance.</summary>
public sealed class MemoryImage
{
    public string Region { get; }
    public byte[] Data { get; }
    public ByteSource[] Source { get; }
    public string? Origin { get; set; }

    public MemoryImage(string region, int size, byte fill = 0xFF)
    {
        Region = region;
        Data = new byte[size];
        Array.Fill(Data, fill);
        Source = new ByteSource[size];
    }

    public static MemoryImage FromFile(string region, byte[] bytes, string origin)
    {
        var m = new MemoryImage(region, bytes.Length) { Origin = origin };
        bytes.CopyTo(m.Data, 0);
        Array.Fill(m.Source, ByteSource.File);
        return m;
    }

    public int Size => Data.Length;

    public void Write(int offset, ReadOnlySpan<byte> bytes, ByteSource src)
    {
        if (offset < 0 || offset + bytes.Length > Data.Length)
            throw new ArgumentOutOfRangeException(nameof(offset), $"Write 0x{offset:X}+{bytes.Length} outside {Region} (0x{Data.Length:X})");
        bytes.CopyTo(Data.AsSpan(offset));
        Source.AsSpan(offset, bytes.Length).Fill(src);
    }

    public long Count(ByteSource s) { long n = 0; foreach (var b in Source) if (b == s) n++; return n; }

    public double CoveragePercent(params ByteSource[] counted)
    {
        long n = 0;
        var set = counted.Length == 0 ? new HashSet<ByteSource> { ByteSource.EcuRead, ByteSource.Capture, ByteSource.File } : counted.ToHashSet();
        foreach (var b in Source) if (set.Contains(b)) n++;
        return Data.Length == 0 ? 0 : n * 100.0 / Data.Length;
    }

    /// <summary>Contiguous runs of the same source, for the coverage bar and reports.</summary>
    public List<(int start, int length, ByteSource src)> Runs()
    {
        var runs = new List<(int, int, ByteSource)>();
        if (Source.Length == 0) return runs;
        int s = 0;
        for (int i = 1; i <= Source.Length; i++)
            if (i == Source.Length || Source[i] != Source[s]) { runs.Add((s, i - s, Source[s])); s = i; }
        return runs;
    }

    /// <summary>
    /// Fills every byte not obtained from the ECU/capture with the reference BIN (same size required),
    /// marking those bytes as <see cref="ByteSource.Reference"/>. Bytes already present are never overwritten.
    /// </summary>
    public int CompleteFromReference(byte[] reference)
    {
        if (reference.Length != Data.Length)
            throw new InvalidDataException($"Reference BIN is {reference.Length} bytes; {Region} image is {Data.Length} bytes.");
        int filled = 0;
        for (int i = 0; i < Data.Length; i++)
            if (Source[i] is ByteSource.Missing or ByteSource.Fill)
            { Data[i] = reference[i]; Source[i] = ByteSource.Reference; filled++; }
        return filled;
    }
}

public static class Hashing
{
    public static string Sha256(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data));

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFF;
        foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFF;
    }
}

public sealed record DiffRange(int Start, int Length);

public sealed record CompareResult(int SizeA, int SizeB, long DifferentBytes, List<DiffRange> Ranges, string ShaA, string ShaB)
{
    public bool Identical => SizeA == SizeB && DifferentBytes == 0;
}

public static class BinaryCompare
{
    /// <summary>Byte-wise comparison. Ranges closer than <paramref name="mergeGap"/> bytes are merged for readability.</summary>
    public static CompareResult Compare(byte[] a, byte[] b, int mergeGap = 0, int maxRanges = 100000)
    {
        int n = Math.Min(a.Length, b.Length);
        var ranges = new List<DiffRange>();
        long diff = 0;
        int i = 0;
        while (i < n)
        {
            if (a[i] == b[i]) { i++; continue; }
            int s = i;
            while (i < n && a[i] != b[i]) { diff++; i++; }
            if (ranges.Count > 0 && s - (ranges[^1].Start + ranges[^1].Length) <= mergeGap)
                ranges[^1] = new DiffRange(ranges[^1].Start, i - ranges[^1].Start);
            else if (ranges.Count < maxRanges) ranges.Add(new DiffRange(s, i - s));
        }
        if (a.Length != b.Length)
        {
            diff += Math.Abs(a.Length - b.Length);
            ranges.Add(new DiffRange(n, Math.Abs(a.Length - b.Length)));
        }
        return new CompareResult(a.Length, b.Length, diff, ranges, Hashing.Sha256(a), Hashing.Sha256(b));
    }
}

public static class HexView
{
    public sealed record Row(int Offset, string Hex, string Ascii, string Sources);

    public static List<Row> Page(byte[] data, int offset, int rows, ByteSource[]? src = null, byte[]? compareTo = null)
    {
        var list = new List<Row>(rows);
        offset = Math.Max(0, offset & ~0xF);
        for (int r = 0; r < rows; r++)
        {
            int o = offset + r * 16;
            if (o >= data.Length) break;
            int n = Math.Min(16, data.Length - o);
            var span = data.AsSpan(o, n);
            var sb = new StringBuilder(16);
            for (int i = 0; i < n; i++)
            {
                char c = src == null ? 'f' : src[o + i] switch
                {
                    ByteSource.Missing => 'm', ByteSource.EcuRead => 'e', ByteSource.Capture => 'c',
                    ByteSource.Reference => 'r', ByteSource.Fill => 'p', _ => 'f',
                };
                if (compareTo != null && (o + i >= compareTo.Length || compareTo[o + i] != data[o + i])) c = 'd';
                sb.Append(c);
            }
            list.Add(new Row(o, Hex.Format(span), Hex.Ascii(span), sb.ToString()));
        }
        return list;
    }
}

/// <summary>Validates sizes and address ranges against MEMORY_MAP.json.</summary>
public sealed class MemoryManager
{
    private readonly MemoryMapDocument _map;
    public MemoryManager(MemoryMapDocument map) { _map = map; }
    public MemoryMapDocument Map => _map;

    public long ExpectedSize(string region) =>
        _map.Region(region)?.Length ?? throw new InvalidDataException($"Region {region} has no size in MEMORY_MAP.json");

    public List<string> ValidateFile(string region, byte[] file)
    {
        var issues = new List<string>();
        var r = _map.Region(region);
        if (r?.Length is not long size) { issues.Add($"Region {region} size is unknown."); return issues; }
        if (file.Length != size)
            issues.Add($"File is {file.Length:N0} bytes (0x{file.Length:X}); {region} is {size:N0} bytes (0x{size:X}).");
        return issues;
    }

    public bool InRegion(string region, long physicalAddress, long length)
    {
        var r = _map.Region(region);
        if (r?.Start is not long s || r.Length is not long l) return false;
        return physicalAddress >= s && physicalAddress + length <= s + l;
    }

    /// <summary>
    /// Translates a protocol (logical) address to a file offset inside a region. Only mappings marked
    /// VERIFIED are used: logical protocol addresses are never assumed to equal physical TC1762 addresses.
    /// </summary>
    public long? LogicalToOffset(string protocol, string region, long logical, bool requireVerified = true)
    {
        foreach (var m in _map.LogicalMappings)
        {
            if (!string.Equals(m.Protocol, protocol, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.Equals(m.Region, region, StringComparison.OrdinalIgnoreCase)) continue;
            if (requireVerified && Evidence.EvidenceText.Parse(m.Status) != Evidence.EvidenceStatus.Verified) continue;
            long ls = ProfileNumbers.ParseLong(m.LogicalStart) ?? -1, fo = ProfileNumbers.ParseLong(m.FileOffset) ?? 0,
                 len = ProfileNumbers.ParseLong(m.Length) ?? 0;
            if (ls >= 0 && logical >= ls && logical < ls + len) return fo + (logical - ls);
        }
        return null;
    }

    public SectorDef? SectorAt(string region, long offset) =>
        _map.Region(region)?.Sectors.FirstOrDefault(s => offset >= s.OffsetValue && offset < s.OffsetValue + s.SizeValue);
}

public sealed record BackupEntry(string Path, string Region, string Operation, DateTime Created, int Size, string Sha256,
                                 string? EcuSerial, string? SoftwareNumber, double CoveragePercent, string? Notes);

/// <summary>Stores every image read from / about to be written to an ECU, with a JSON manifest and SHA-256.</summary>
public sealed class BackupManager
{
    public string Root { get; }
    public BackupManager(string root) { Root = root; Directory.CreateDirectory(root); }

    public BackupEntry Save(MemoryImage image, string operation, string? serial, string? sw, string? notes = null)
    {
        var dir = Path.Combine(Root, Sanitize(serial ?? "unknown-ecu"));
        Directory.CreateDirectory(dir);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var path = Path.Combine(dir, $"{stamp}_{image.Region}_{Sanitize(operation)}.bin");
        File.WriteAllBytes(path, image.Data);
        var entry = new BackupEntry(path, image.Region, operation, DateTime.Now, image.Size, Hashing.Sha256(image.Data),
            serial, sw, Math.Round(image.CoveragePercent(), 3), notes);
        File.WriteAllText(path + ".json", JsonSerializer.Serialize(new
        {
            entry,
            coverage = image.Runs().Select(r => new { start = $"0x{r.start:X6}", length = r.length, source = r.src.ToString() }),
        }, new JsonSerializerOptions { WriteIndented = true }));
        return entry;
    }

    public List<BackupEntry> List()
    {
        var list = new List<BackupEntry>();
        foreach (var f in Directory.EnumerateFiles(Root, "*.bin.json", SearchOption.AllDirectories))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f));
                var e = doc.RootElement.GetProperty("entry").Deserialize<BackupEntry>();
                if (e != null) list.Add(e);
            }
            catch { }
        }
        return list.OrderByDescending(e => e.Created).ToList();
    }

    /// <summary>Re-hashes a backup and compares with its manifest.</summary>
    public bool VerifyIntegrity(BackupEntry e) => File.Exists(e.Path) && Hashing.Sha256(File.ReadAllBytes(e.Path)) == e.Sha256;

    private static string Sanitize(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));
}
