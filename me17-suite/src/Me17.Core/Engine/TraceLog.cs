using System.Collections.Concurrent;

namespace Me17.Core.Engine;

public enum TraceKind { Info, Tx, Rx, Warning, Error, Protocol }

public sealed record TraceEntry(DateTime Time, TraceKind Kind, string Channel, string Text);

/// <summary>Central, thread-safe trace sink shared by every engine. The UI subscribes to it.</summary>
public sealed class TraceLog
{
    private readonly ConcurrentQueue<TraceEntry> _history = new();
    private const int MaxHistory = 20000;
    public event Action<TraceEntry>? Entry;

    public void Write(TraceKind kind, string channel, string text)
    {
        var e = new TraceEntry(DateTime.Now, kind, channel, text);
        _history.Enqueue(e);
        while (_history.Count > MaxHistory && _history.TryDequeue(out _)) { }
        Entry?.Invoke(e);
    }

    public void Info(string ch, string t) => Write(TraceKind.Info, ch, t);
    public void Warn(string ch, string t) => Write(TraceKind.Warning, ch, t);
    public void Error(string ch, string t) => Write(TraceKind.Error, ch, t);

    public IReadOnlyList<TraceEntry> Snapshot() => _history.ToArray();

    public void SaveTo(string path)
    {
        using var w = new StreamWriter(path);
        foreach (var e in _history)
            w.WriteLine($"{e.Time:HH:mm:ss.fff}\t{e.Kind}\t{e.Channel}\t{e.Text}");
    }
}

/// <summary>Progress of a long operation, reported to the UI.</summary>
public sealed record OperationProgress(
    string Operation, long Done, long Total, double BytesPerSecond, TimeSpan Elapsed, string Stage)
{
    public double Percent => Total <= 0 ? 0 : Math.Min(100.0, Done * 100.0 / Total);
    public long Remaining => Math.Max(0, Total - Done);
}

public sealed class OperationException : Exception
{
    public string Code { get; }
    public OperationException(string code, string message) : base(message) { Code = code; }
}
