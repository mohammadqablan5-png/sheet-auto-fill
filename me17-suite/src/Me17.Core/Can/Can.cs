using Me17.Core.Engine;

namespace Me17.Core.Can;

public enum CanDirection { Rx, Tx }

/// <summary>A classic CAN frame (max 8 data bytes).</summary>
public sealed record CanFrame(uint Id, byte[] Data, double TimestampMs = 0, CanDirection Direction = CanDirection.Rx,
                              bool Extended = false, bool Remote = false, bool IsError = false)
{
    public int Dlc => Data.Length;
    public override string ToString() =>
        $"{TimestampMs,12:F3} {(Direction == CanDirection.Tx ? "Tx" : "Rx")} {(Extended ? Id.ToString("X8") : Id.ToString("X3"))} [{Dlc}] {Hex.Format(Data)}";

    /// <summary>Approximate bit length on the wire (with worst-case stuffing excluded), used for passive bitrate estimation.</summary>
    public int NominalBits => (Extended ? 67 : 47) + 8 * Dlc;
}

public enum BusState { Unknown, Active, ErrorWarning, ErrorPassive, BusOff }

public sealed record ChannelStatus(bool Open, BusState Bus, string? Detail = null);

/// <summary>
/// A raw CAN channel: J2534 (Scanmatik), PCAN, simulator, ... Everything above this layer
/// (ISO-TP, KWP2000, CCP, UDS) is implemented in software so every protocol runs on the same
/// channel and identically on every adapter.
/// </summary>
public interface ICanChannel : IDisposable
{
    string Name { get; }
    bool IsOpen { get; }
    /// <summary>True when the channel was opened in listen-only mode; <see cref="Send"/> must then throw.</summary>
    bool ListenOnly { get; }
    int Bitrate { get; }
    void Open(int bitrate, bool listenOnly);
    void Close();
    void Send(CanFrame frame);
    /// <summary>Blocks up to <paramref name="timeoutMs"/> for the next frame; null on timeout.</summary>
    CanFrame? Receive(int timeoutMs);
    ChannelStatus GetStatus();
    /// <summary>Battery voltage if the adapter reports it (J2534 READ_VBATT), else null.</summary>
    double? ReadBatteryVoltage();
}
