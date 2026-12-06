using System.Runtime.InteropServices;
using Me17.Core.Can;

namespace Me17.Hardware.Pcan;

/// <summary>PEAK PCAN-Basic API (PCANBasic.dll). Supports true listen-only for passive monitoring.</summary>
internal static class PcanBasic
{
    public const ushort PCAN_USBBUS1 = 0x51;
    public const ushort PCAN_BAUD_500K = 0x001C, PCAN_BAUD_250K = 0x011C, PCAN_BAUD_125K = 0x031C, PCAN_BAUD_1M = 0x0014;
    public const byte PCAN_LISTEN_ONLY = 0x08;
    public const uint PCAN_PARAMETER_ON = 1;
    public const uint PCAN_ERROR_OK = 0, PCAN_ERROR_QRCVEMPTY = 0x20, PCAN_ERROR_BUSLIGHT = 0x04, PCAN_ERROR_BUSHEAVY = 0x08,
        PCAN_ERROR_BUSOFF = 0x10, PCAN_ERROR_BUSPASSIVE = 0x40000, PCAN_ERROR_ILLHW = 0x1400, PCAN_ERROR_INITIALIZE = 0x4000000;
    public const byte MSGTYPE_STANDARD = 0, MSGTYPE_RTR = 1, MSGTYPE_EXTENDED = 2, MSGTYPE_STATUS = 0x80, MSGTYPE_ERRFRAME = 0x40;

    [StructLayout(LayoutKind.Sequential)]
    public struct TPCANMsg { public uint ID; public byte MSGTYPE; public byte LEN; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public byte[] DATA; }

    [StructLayout(LayoutKind.Sequential)]
    public struct TPCANTimestamp { public uint millis; public ushort millis_overflow; public ushort micros; }

    [DllImport("PCANBasic.dll", EntryPoint = "CAN_Initialize")] public static extern uint Initialize(ushort ch, ushort baud, byte hwType, uint ioPort, ushort irq);
    [DllImport("PCANBasic.dll", EntryPoint = "CAN_Uninitialize")] public static extern uint Uninitialize(ushort ch);
    [DllImport("PCANBasic.dll", EntryPoint = "CAN_Read")] public static extern uint Read(ushort ch, out TPCANMsg msg, out TPCANTimestamp ts);
    [DllImport("PCANBasic.dll", EntryPoint = "CAN_Write")] public static extern uint Write(ushort ch, ref TPCANMsg msg);
    [DllImport("PCANBasic.dll", EntryPoint = "CAN_GetStatus")] public static extern uint GetStatus(ushort ch);
    [DllImport("PCANBasic.dll", EntryPoint = "CAN_SetValue")] public static extern uint SetValue(ushort ch, byte param, ref uint value, uint len);
}

public sealed class PcanChannel : ICanChannel
{
    private readonly ushort _handle;
    public PcanChannel(ushort handle = PcanBasic.PCAN_USBBUS1) { _handle = handle; }
    public string Name => $"PCAN-USB (0x{_handle:X2})";
    public bool IsOpen { get; private set; }
    public bool ListenOnly { get; private set; }
    public int Bitrate { get; private set; }

    public void Open(int bitrate, bool listenOnly)
    {
        ushort baud = bitrate switch
        {
            500000 => PcanBasic.PCAN_BAUD_500K, 250000 => PcanBasic.PCAN_BAUD_250K, 125000 => PcanBasic.PCAN_BAUD_125K,
            1000000 => PcanBasic.PCAN_BAUD_1M, _ => throw new NotSupportedException($"bitrate {bitrate}"),
        };
        if (listenOnly)
        {
            uint on = PcanBasic.PCAN_PARAMETER_ON;
            PcanBasic.SetValue(_handle, PcanBasic.PCAN_LISTEN_ONLY, ref on, 4); // must be set before initialisation
        }
        var rc = PcanBasic.Initialize(_handle, baud, 0, 0, 0);
        if (rc != PcanBasic.PCAN_ERROR_OK) throw new IOException($"PCAN initialise failed: 0x{rc:X}");
        IsOpen = true; ListenOnly = listenOnly; Bitrate = bitrate;
    }

    public void Close() { if (IsOpen) PcanBasic.Uninitialize(_handle); IsOpen = false; }

    public void Send(CanFrame f)
    {
        if (ListenOnly) throw new InvalidOperationException("listen-only");
        var m = new PcanBasic.TPCANMsg { ID = f.Id, MSGTYPE = f.Extended ? PcanBasic.MSGTYPE_EXTENDED : PcanBasic.MSGTYPE_STANDARD, LEN = (byte)f.Data.Length, DATA = new byte[8] };
        f.Data.CopyTo(m.DATA, 0);
        var rc = PcanBasic.Write(_handle, ref m);
        if (rc != 0) throw new IOException($"PCAN write failed: 0x{rc:X}");
    }

    public CanFrame? Receive(int timeoutMs)
    {
        var until = Environment.TickCount64 + timeoutMs;
        do
        {
            var rc = PcanBasic.Read(_handle, out var m, out var ts);
            if (rc == PcanBasic.PCAN_ERROR_OK)
            {
                if ((m.MSGTYPE & PcanBasic.MSGTYPE_STATUS) != 0) continue;
                double t = (ts.millis + 0x100000000L * ts.millis_overflow) + ts.micros / 1000.0;
                bool err = (m.MSGTYPE & PcanBasic.MSGTYPE_ERRFRAME) != 0;
                return new CanFrame(m.ID, m.DATA.AsSpan(0, Math.Min(8, (int)m.LEN)).ToArray(), t, CanDirection.Rx,
                    (m.MSGTYPE & PcanBasic.MSGTYPE_EXTENDED) != 0, (m.MSGTYPE & PcanBasic.MSGTYPE_RTR) != 0, err);
            }
            if (rc != PcanBasic.PCAN_ERROR_QRCVEMPTY && (rc & PcanBasic.PCAN_ERROR_ILLHW) != 0) throw new IOException("PCAN hardware lost");
            Thread.Sleep(1);
        } while (Environment.TickCount64 < until);
        return null;
    }

    public ChannelStatus GetStatus()
    {
        var s = PcanBasic.GetStatus(_handle);
        var bus = (s & PcanBasic.PCAN_ERROR_BUSOFF) != 0 ? BusState.BusOff
            : (s & PcanBasic.PCAN_ERROR_BUSPASSIVE) != 0 ? BusState.ErrorPassive
            : (s & (PcanBasic.PCAN_ERROR_BUSHEAVY | PcanBasic.PCAN_ERROR_BUSLIGHT)) != 0 ? BusState.ErrorWarning : BusState.Active;
        bool open = (s & PcanBasic.PCAN_ERROR_ILLHW) == 0 && (s & PcanBasic.PCAN_ERROR_INITIALIZE) == 0;
        return new ChannelStatus(open && IsOpen, bus, $"PCAN status 0x{s:X}");
    }

    public double? ReadBatteryVoltage() => null;
    public void Dispose() => Close();
}
