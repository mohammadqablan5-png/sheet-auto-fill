using System.Text;
using Me17.Core.Memory;
using Me17.Core.Profiles;

namespace Me17.Core.Binary;

public sealed record BlockStat(int Offset, int Length, string Label, double Entropy, double ErasedPercent, double ZeroPercent, bool Erased);
public sealed record FoundString(int Offset, string Text);

public sealed record BinaryReport(
    string Name, int Size, long? ExpectedSize, bool SizeMatches, string Sha256, string Crc32,
    double ErasedPercent, double ZeroPercent, List<BlockStat> Blocks, List<FoundString> Strings,
    Dictionary<string, List<int>> IdentifierHits, List<string> Warnings);

/// <summary>Offline analysis of BIN files: size, hashes, per-sector statistics, embedded identifiers.</summary>
public static class BinaryAnalyzer
{
    public static BinaryReport Analyze(string name, byte[] data, long? expectedSize, IEnumerable<SectorDef>? sectors = null,
                                       IEnumerable<string>? identifiers = null, int minString = 8, int maxStrings = 400)
    {
        var warnings = new List<string>();
        bool sizeOk = expectedSize == null || data.Length == expectedSize;
        if (!sizeOk) warnings.Add($"Size {data.Length:N0} B (0x{data.Length:X}) differs from expected {expectedSize:N0} B (0x{expectedSize:X}).");

        var blocks = new List<BlockStat>();
        var secs = sectors?.ToList();
        if (secs != null && secs.Count > 0 && sizeOk)
            foreach (var s in secs) blocks.Add(Block(data, (int)s.OffsetValue, (int)s.SizeValue, s.Label ?? $"S{s.Index}"));
        else
            for (int o = 0; o < data.Length; o += 0x4000) blocks.Add(Block(data, o, Math.Min(0x4000, data.Length - o), $"0x{o:X6}"));

        long ff = 0, zero = 0;
        foreach (var b in data) { if (b == 0xFF) ff++; else if (b == 0) zero++; }
        if (data.Length > 0 && ff == data.Length) warnings.Add("File is completely erased (all 0xFF).");
        if (data.Length > 0 && zero == data.Length) warnings.Add("File is all zeros — likely a failed read.");

        var strings = new List<FoundString>();
        int run = -1;
        for (int i = 0; i <= data.Length && strings.Count < maxStrings; i++)
        {
            bool p = i < data.Length && data[i] is >= 0x20 and < 0x7F;
            if (p && run < 0) run = i;
            else if (!p && run >= 0)
            {
                if (i - run >= minString) strings.Add(new FoundString(run, Encoding.ASCII.GetString(data, run, Math.Min(i - run, 120))));
                run = -1;
            }
        }

        var hits = new Dictionary<string, List<int>>();
        foreach (var id in (identifiers ?? Enumerable.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s) && s.Length >= 4).Distinct())
            hits[id] = FindAll(data, Encoding.ASCII.GetBytes(id.Trim()), 16);

        return new BinaryReport(name, data.Length, expectedSize, sizeOk, Hashing.Sha256(data), Hashing.Crc32(data).ToString("X8"),
            data.Length == 0 ? 0 : ff * 100.0 / data.Length, data.Length == 0 ? 0 : zero * 100.0 / data.Length,
            blocks, strings, hits, warnings);
    }

    private static BlockStat Block(byte[] d, int off, int len, string label)
    {
        if (off >= d.Length) return new BlockStat(off, 0, label, 0, 0, 0, false);
        len = Math.Min(len, d.Length - off);
        Span<int> hist = stackalloc int[256];
        for (int i = off; i < off + len; i++) hist[d[i]]++;
        double h = 0;
        for (int i = 0; i < 256; i++) if (hist[i] > 0) { double p = hist[i] / (double)len; h -= p * Math.Log2(p); }
        return new BlockStat(off, len, label, Math.Round(h, 3), Math.Round(hist[0xFF] * 100.0 / len, 2),
            Math.Round(hist[0] * 100.0 / len, 2), hist[0xFF] == len);
    }

    public static List<int> FindAll(byte[] hay, byte[] needle, int max = int.MaxValue)
    {
        var r = new List<int>();
        if (needle.Length == 0) return r;
        for (int pos = 0; pos <= hay.Length - needle.Length && r.Count < max;)
        {
            int k = hay.AsSpan(pos).IndexOf(needle);
            if (k < 0) break;
            r.Add(pos + k);
            pos += k + 1;
        }
        return r;
    }
}
