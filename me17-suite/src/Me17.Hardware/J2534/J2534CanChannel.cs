using Me17.Core.Can;

namespace Me17.Hardware.J2534;

/// <summary>
/// Raw CAN (ProtocolID CAN) on a J2534 device. ISO-TP, KWP2000 and CCP all run in software above this
/// channel, so the same engines drive Scanmatik 2, Scanmatik 3 or any other PassThru device.
/// J2534 has no listen-only mode: in passive monitoring the adapter still acknowledges frames, but the
/// application never transmits.
/// </summary>
public sealed unsafe class J2534CanChannel : ICanChannel
{
    private readonly J2534DeviceInfo _info;
    private J2534Api? _api;
    private uint _dev, _ch;
    private bool _devOpen;
    private readonly PassThruMsg* _rx;
    private const int RxBatch = 64;
    private readonly Queue<CanFrame> _pending = new();
    private readonly object _io = new();

    public J2534CanChannel(J2534DeviceInfo info)
    {
        _info = info;
        _rx = (PassThruMsg*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)(sizeof(PassThruMsg) * RxBatch));
    }

    public string Name => _info.Name;
    public bool IsOpen { get; private set; }
    public bool ListenOnly { get; private set; }
    public int Bitrate { get; private set; }
    public string Firmware { get; private set; } = "";
    public string DllVersion { get; private set; } = "";
    public string ApiVersion { get; private set; } = "";

    public void Open(int bitrate, bool listenOnly)
    {
        _api = new J2534Api(_info.FunctionLibrary);
        _dev = _api.Open(); _devOpen = true;
        (Firmware, DllVersion, ApiVersion) = _api.ReadVersion(_dev);
        _ch = _api.Connect(_dev, J2534Const.CAN, 0, (uint)bitrate);
        // pass everything with 11-bit ids: mask 0 / pattern 0
        PassThruMsg mask = default, pattern = default;
        mask.ProtocolID = pattern.ProtocolID = J2534Const.CAN;
        mask.DataSize = pattern.DataSize = 4;
        _api.StartFilter(_ch, J2534Const.PASS_FILTER, &mask, &pattern);
        _api.Ioctl(_ch, J2534Const.CLEAR_RX_BUFFER, null, null);
        Bitrate = bitrate; ListenOnly = listenOnly; IsOpen = true;
    }

    public void Close()
    {
        if (_api == null) return;
        lock (_io)
        {
            if (IsOpen) _api.Disconnect(_ch);
            if (_devOpen) _api.Close(_dev);
            IsOpen = false; _devOpen = false;
            _api.Dispose(); _api = null;
        }
    }

    public void Send(CanFrame f)
    {
        if (ListenOnly) throw new InvalidOperationException("listen-only");
        var api = _api ?? throw new InvalidOperationException("closed");
        PassThruMsg m = default;
        m.ProtocolID = J2534Const.CAN;
        m.TxFlags = f.Extended ? J2534Const.CAN_29BIT_ID : 0;
        m.DataSize = (uint)(4 + f.Data.Length);
        m.Data[0] = (byte)(f.Id >> 24); m.Data[1] = (byte)(f.Id >> 16); m.Data[2] = (byte)(f.Id >> 8); m.Data[3] = (byte)f.Id;
        for (int i = 0; i < f.Data.Length; i++) m.Data[4 + i] = f.Data[i];
        uint n = 1;
        int rc;
        lock (_io) rc = api.Write(_ch, &m, ref n, 100);
        api.Check(rc, "PassThruWriteMsgs");
    }

    public CanFrame? Receive(int timeoutMs)
    {
        if (_pending.Count > 0) return _pending.Dequeue();
        var api = _api ?? throw new InvalidOperationException("closed");
        // Poll in 1 ms slices so a pending read never holds the device lock long enough to delay a transmit.
        uint n = 0;
        long until = Environment.TickCount64 + Math.Max(0, timeoutMs);
        do
        {
            n = RxBatch;
            int rc;
            lock (_io) rc = api.Read(_ch, _rx, ref n, 1);
            if (rc == 0x08) throw new IOException("J2534 device not connected");
            if (rc != 0 && rc != 0x09 && rc != 0x10) api.Check(rc, "PassThruReadMsgs");
            if (n > 0) break;
        } while (Environment.TickCount64 < until);
        for (int i = 0; i < n; i++)
        {
            var m = _rx + i;
            if ((m->RxStatus & (J2534Const.TX_MSG_TYPE | J2534Const.TX_INDICATION)) != 0) continue; // own echo / tx confirmation
            if (m->DataSize < 4) continue;
            uint id = (uint)(m->Data[0] << 24 | m->Data[1] << 16 | m->Data[2] << 8 | m->Data[3]);
            int len = (int)Math.Min(8, m->DataSize - 4);
            var d = new byte[len];
            for (int k = 0; k < len; k++) d[k] = m->Data[4 + k];
            _pending.Enqueue(new CanFrame(id & 0x1FFFFFFF, d, m->Timestamp / 1000.0, CanDirection.Rx, (m->RxStatus & J2534Const.CAN_29BIT_ID) != 0));
        }
        return _pending.Count > 0 ? _pending.Dequeue() : null;
    }

    public ChannelStatus GetStatus() => new(IsOpen, IsOpen ? BusState.Active : BusState.Unknown, null);

    public double? ReadBatteryVoltage()
    {
        if (_api == null || !_devOpen) return null;
        uint mv = 0;
        int rc;
        lock (_io) rc = _api.Ioctl(_dev, J2534Const.READ_VBATT, null, &mv);
        return rc == 0 ? mv / 1000.0 : null;
    }

    public void Dispose()
    {
        Close();
        System.Runtime.InteropServices.NativeMemory.Free(_rx);
    }
}
