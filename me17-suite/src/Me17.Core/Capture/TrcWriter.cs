using System.Globalization;
using System.Text;
using Me17.Core.Can;
using Me17.Core.Engine;

namespace Me17.Core.Capture;

/// <summary>Writes frames as a PCAN-View v1.1 .trc file (used for simulator recordings and exports).</summary>
public static class TrcWriter
{
    public static void Write(string path, IEnumerable<CanFrame> frames, string comment)
    {
        var sb = new StringBuilder();
        sb.AppendLine(";$FILEVERSION=1.1");
        sb.AppendLine($";   {comment}");
        sb.AppendLine(";   Bit rate: 500 kbit/s");
        sb.AppendLine(";   Message Number");
        sb.AppendLine(";   |         Time Offset (ms)");
        sb.AppendLine(";   |         |        Type");
        sb.AppendLine(";   |         |        |        ID (hex)");
        sb.AppendLine(";   |         |        |        |     Data Length");
        sb.AppendLine(";   |         |        |        |     |   Data Bytes (hex) ...");
        sb.AppendLine(";---+--   ----+----  --+--  ----+---  +  -+ -- -- -- -- -- -- --");
        int n = 1;
        foreach (var f in frames)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{n++,6})  {f.TimestampMs,12:F1}  {(f.Direction == CanDirection.Tx ? "Tx" : "Rx"),-4}  {f.Id,8:X4}  {f.Dlc}  {Hex.Format(f.Data)}"));
        File.WriteAllText(path, sb.ToString());
    }
}

/// <summary>Decorator that records every frame passing through a channel (both directions).</summary>
public sealed class RecordingChannel : ICanChannel
{
    private readonly ICanChannel _inner;
    private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
    public List<CanFrame> Frames { get; } = new();
    public RecordingChannel(ICanChannel inner) { _inner = inner; }
    public string Name => _inner.Name + " (recording)";
    public bool IsOpen => _inner.IsOpen;
    public bool ListenOnly => _inner.ListenOnly;
    public int Bitrate => _inner.Bitrate;
    public void Open(int bitrate, bool listenOnly) => _inner.Open(bitrate, listenOnly);
    public void Close() => _inner.Close();
    public void Send(CanFrame f) { lock (Frames) Frames.Add(f with { TimestampMs = _sw.Elapsed.TotalMilliseconds, Direction = CanDirection.Tx }); _inner.Send(f); }
    public CanFrame? Receive(int timeoutMs)
    {
        var f = _inner.Receive(timeoutMs);
        if (f != null) lock (Frames) Frames.Add(f with { TimestampMs = _sw.Elapsed.TotalMilliseconds, Direction = CanDirection.Rx });
        return f;
    }
    public ChannelStatus GetStatus() => _inner.GetStatus();
    public double? ReadBatteryVoltage() => _inner.ReadBatteryVoltage();
    public void Dispose() => _inner.Dispose();
}
