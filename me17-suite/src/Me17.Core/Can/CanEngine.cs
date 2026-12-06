using System.Collections.Concurrent;
using System.Diagnostics;
using Me17.Core.Engine;

namespace Me17.Core.Can;

/// <summary>
/// Owns the open channel, runs the receive pump, dispatches frames to per-ID queues, keeps the
/// traffic trace and watches the bus state (bus-off, adapter lost). Passive monitoring mode is
/// enforced here: in that mode nothing can be transmitted.
/// </summary>
public sealed class CanEngine : IDisposable
{
    private readonly TraceLog _log;
    private ICanChannel? _channel;
    private Thread? _pump;
    private volatile bool _running;
    private readonly ConcurrentDictionary<uint, BlockingCollection<CanFrame>> _queues = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _txLock = new();

    public event Action<CanFrame>? FrameObserved;
    public event Action<BusState, string>? BusFault;

    public CanEngine(TraceLog log) { _log = log; }

    public ICanChannel? Channel => _channel;
    public bool IsOpen => _channel?.IsOpen == true;
    public bool PassiveMode { get; private set; }
    public long FramesRx { get; private set; }
    public long FramesTx { get; private set; }
    public BusState LastBusState { get; private set; } = BusState.Unknown;
    public bool TraceFrames { get; set; } = true;

    public void Attach(ICanChannel channel, int bitrate, bool passive)
    {
        Detach();
        channel.Open(bitrate, passive);
        _channel = channel;
        PassiveMode = passive;
        FramesRx = FramesTx = 0;
        _running = true;
        _pump = new Thread(Pump) { IsBackground = true, Name = "CAN RX pump" };
        _pump.Start();
        _log.Info("CAN", $"Channel {channel.Name} open at {bitrate} bit/s{(passive ? " (PASSIVE MONITORING — transmit disabled)" : "")}");
    }

    public void Detach()
    {
        _running = false;
        _pump?.Join(1000);
        _pump = null;
        if (_channel != null)
        {
            try { _channel.Close(); } catch (Exception ex) { _log.Warn("CAN", "Close: " + ex.Message); }
            _log.Info("CAN", $"Channel {_channel.Name} closed");
        }
        _channel = null;
        foreach (var q in _queues.Values) q.Dispose();
        _queues.Clear();
    }

    /// <summary>Registers interest in an ID. Frames for unregistered IDs are only traced/observed.</summary>
    public void Subscribe(uint id) => _queues.GetOrAdd(id, _ => new BlockingCollection<CanFrame>(new ConcurrentQueue<CanFrame>(), 100000));

    public void Flush(uint id)
    {
        if (_queues.TryGetValue(id, out var q)) while (q.TryTake(out _)) { }
    }

    public CanFrame? Receive(uint id, int timeoutMs)
    {
        var q = _queues.GetOrAdd(id, _ => new BlockingCollection<CanFrame>(new ConcurrentQueue<CanFrame>(), 100000));
        return q.TryTake(out var f, timeoutMs) ? f : null;
    }

    public void Send(uint id, byte[] data)
    {
        if (_channel == null || !_channel.IsOpen) throw new OperationException("NOT_CONNECTED", "No CAN channel is open.");
        if (PassiveMode || _channel.ListenOnly) throw new OperationException("PASSIVE", "Passive monitoring mode: transmitting is disabled.");
        if (data.Length > 8) throw new ArgumentException("Classic CAN frames carry at most 8 bytes.");
        if (LastBusState == BusState.BusOff) throw new OperationException("BUS_OFF", "CAN controller is bus-off. Check wiring, termination and bitrate.");
        var f = new CanFrame(id, data, _clock.Elapsed.TotalMilliseconds, CanDirection.Tx);
        lock (_txLock) { _channel.Send(f); }
        FramesTx++;
        if (TraceFrames) _log.Write(TraceKind.Tx, "CAN", $"{id:X3}  {Hex.Format(data)}");
        FrameObserved?.Invoke(f);
    }

    private void Pump()
    {
        int statusCounter = 0;
        while (_running)
        {
            var ch = _channel;
            if (ch == null) break;
            CanFrame? f;
            try { f = ch.Receive(20); }
            catch (Exception ex)
            {
                _log.Error("CAN", "Adapter read failed: " + ex.Message);
                BusFault?.Invoke(BusState.Unknown, "ADAPTER_LOST: " + ex.Message);
                _running = false;
                break;
            }
            if (f != null)
            {
                if (f.IsError) { _log.Warn("CAN", "Error frame on bus"); continue; }
                FramesRx++;
                f = f with { TimestampMs = f.TimestampMs > 0 ? f.TimestampMs : _clock.Elapsed.TotalMilliseconds };
                if (_queues.TryGetValue(f.Id, out var q)) q.TryAdd(f);
                if (TraceFrames) _log.Write(TraceKind.Rx, "CAN", $"{f.Id:X3}  {Hex.Format(f.Data)}");
                FrameObserved?.Invoke(f);
            }
            if (++statusCounter >= 25)
            {
                statusCounter = 0;
                try
                {
                    var st = ch.GetStatus();
                    if (st.Bus != LastBusState)
                    {
                        LastBusState = st.Bus;
                        if (st.Bus is BusState.BusOff or BusState.ErrorPassive)
                        {
                            _log.Error("CAN", $"Bus state {st.Bus}: {st.Detail}");
                            BusFault?.Invoke(st.Bus, st.Detail ?? st.Bus.ToString());
                        }
                    }
                    if (!st.Open)
                    {
                        BusFault?.Invoke(BusState.Unknown, "ADAPTER_LOST: " + (st.Detail ?? "device disconnected"));
                        _running = false;
                    }
                }
                catch (Exception ex) { _log.Warn("CAN", "Status query failed: " + ex.Message); }
            }
        }
    }

    public void Dispose() => Detach();
}
