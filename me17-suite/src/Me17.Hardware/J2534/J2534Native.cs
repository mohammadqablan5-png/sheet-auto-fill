using System.Runtime.InteropServices;
using System.Text;

namespace Me17.Hardware.J2534;

/// <summary>SAE J2534-1 v04.04 constants.</summary>
public static class J2534Const
{
    public const uint CAN = 5, ISO15765 = 6;
    public const uint CAN_29BIT_ID = 0x100, CAN_ID_BOTH = 0x800;
    public const uint PASS_FILTER = 1, BLOCK_FILTER = 2;
    public const uint GET_CONFIG = 1, SET_CONFIG = 2, READ_VBATT = 3, CLEAR_TX_BUFFER = 7, CLEAR_RX_BUFFER = 8, CLEAR_MSG_FILTERS = 0x0A;
    public const uint DATA_RATE = 1, LOOPBACK = 3;
    public const uint TX_MSG_TYPE = 0x01, START_OF_MESSAGE = 0x02, RX_BREAK = 0x04, TX_INDICATION = 0x08;

    public static readonly Dictionary<int, string> Errors = new()
    {
        [0x00] = "STATUS_NOERROR", [0x01] = "ERR_NOT_SUPPORTED", [0x02] = "ERR_INVALID_CHANNEL_ID", [0x03] = "ERR_INVALID_PROTOCOL_ID",
        [0x04] = "ERR_NULL_PARAMETER", [0x05] = "ERR_INVALID_IOCTL_VALUE", [0x06] = "ERR_INVALID_FLAGS", [0x07] = "ERR_FAILED",
        [0x08] = "ERR_DEVICE_NOT_CONNECTED", [0x09] = "ERR_TIMEOUT", [0x0A] = "ERR_INVALID_MSG", [0x0B] = "ERR_INVALID_TIME_INTERVAL",
        [0x0C] = "ERR_EXCEEDED_LIMIT", [0x0D] = "ERR_INVALID_MSG_ID", [0x0E] = "ERR_DEVICE_IN_USE", [0x0F] = "ERR_INVALID_IOCTL_ID",
        [0x10] = "ERR_BUFFER_EMPTY", [0x11] = "ERR_BUFFER_FULL", [0x12] = "ERR_BUFFER_OVERFLOW", [0x13] = "ERR_PIN_INVALID",
        [0x14] = "ERR_CHANNEL_IN_USE", [0x15] = "ERR_MSG_PROTOCOL_ID", [0x16] = "ERR_INVALID_FILTER_ID", [0x17] = "ERR_NO_FLOW_CONTROL",
        [0x18] = "ERR_NOT_UNIQUE", [0x19] = "ERR_INVALID_BAUDRATE", [0x1A] = "ERR_INVALID_DEVICE_ID",
    };
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct PassThruMsg
{
    public uint ProtocolID;
    public uint RxStatus;
    public uint TxFlags;
    public uint Timestamp;
    public uint DataSize;
    public uint ExtraDataIndex;
    public fixed byte Data[4128];
}

[StructLayout(LayoutKind.Sequential)]
public struct SConfig { public uint Parameter; public uint Value; }

[StructLayout(LayoutKind.Sequential)]
public unsafe struct SConfigList { public uint NumOfParams; public SConfig* ConfigPtr; }

/// <summary>Late-bound J2534 DLL (path from the PassThruSupport.04.04 registry key). All exports are __stdcall.</summary>
public sealed unsafe class J2534Api : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int OpenFn(IntPtr name, out uint deviceId);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CloseFn(uint deviceId);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ConnectFn(uint deviceId, uint protocolId, uint flags, uint baud, out uint channelId);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DisconnectFn(uint channelId);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReadMsgsFn(uint channelId, PassThruMsg* msgs, ref uint num, uint timeout);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int WriteMsgsFn(uint channelId, PassThruMsg* msgs, ref uint num, uint timeout);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int StartFilterFn(uint channelId, uint type, PassThruMsg* mask, PassThruMsg* pattern, PassThruMsg* flow, out uint filterId);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int IoctlFn(uint channelId, uint ioctlId, void* input, void* output);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReadVersionFn(uint deviceId, byte* fw, byte* dll, byte* api);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int LastErrorFn(byte* desc);

    private readonly IntPtr _lib;
    private readonly OpenFn _open; private readonly CloseFn _close; private readonly ConnectFn _connect; private readonly DisconnectFn _disconnect;
    private readonly ReadMsgsFn _read; private readonly WriteMsgsFn _write; private readonly StartFilterFn _filter; private readonly IoctlFn _ioctl;
    private readonly ReadVersionFn? _version; private readonly LastErrorFn? _lastError;

    public string DllPath { get; }

    public J2534Api(string dllPath)
    {
        DllPath = dllPath;
        try { _lib = NativeLibrary.Load(dllPath); }
        catch (BadImageFormatException)
        {
            throw new InvalidOperationException($"{Path.GetFileName(dllPath)} does not match this process ({(Environment.Is64BitProcess ? "64" : "32")}-bit). " +
                "Most J2534 drivers are 32-bit: run the x86 build of ME17 Suite.");
        }
        T F<T>(string n) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_lib, n));
        _open = F<OpenFn>("PassThruOpen"); _close = F<CloseFn>("PassThruClose"); _connect = F<ConnectFn>("PassThruConnect");
        _disconnect = F<DisconnectFn>("PassThruDisconnect"); _read = F<ReadMsgsFn>("PassThruReadMsgs"); _write = F<WriteMsgsFn>("PassThruWriteMsgs");
        _filter = F<StartFilterFn>("PassThruStartMsgFilter"); _ioctl = F<IoctlFn>("PassThruIoctl");
        if (NativeLibrary.TryGetExport(_lib, "PassThruReadVersion", out var v)) _version = Marshal.GetDelegateForFunctionPointer<ReadVersionFn>(v);
        if (NativeLibrary.TryGetExport(_lib, "PassThruGetLastError", out var e)) _lastError = Marshal.GetDelegateForFunctionPointer<LastErrorFn>(e);
    }

    public string LastError()
    {
        if (_lastError == null) return "";
        var buf = stackalloc byte[256];
        _lastError(buf);
        return Marshal.PtrToStringAnsi((IntPtr)buf) ?? "";
    }

    public void Check(int rc, string what)
    {
        if (rc == 0) return;
        var name = J2534Const.Errors.TryGetValue(rc, out var n) ? n : $"0x{rc:X2}";
        throw new J2534Exception(rc, $"{what}: {name} {LastError()}".Trim());
    }

    public uint Open() { Check(_open(IntPtr.Zero, out var id), "PassThruOpen"); return id; }
    public void Close(uint dev) => _close(dev);
    public uint Connect(uint dev, uint proto, uint flags, uint baud) { Check(_connect(dev, proto, flags, baud, out var ch), "PassThruConnect"); return ch; }
    public void Disconnect(uint ch) => _disconnect(ch);
    public int Read(uint ch, PassThruMsg* msgs, ref uint num, uint timeout) => _read(ch, msgs, ref num, timeout);
    public int Write(uint ch, PassThruMsg* msgs, ref uint num, uint timeout) => _write(ch, msgs, ref num, timeout);
    public uint StartFilter(uint ch, uint type, PassThruMsg* mask, PassThruMsg* pattern) { Check(_filter(ch, type, mask, pattern, null, out var id), "PassThruStartMsgFilter"); return id; }
    public int Ioctl(uint ch, uint id, void* input, void* output) => _ioctl(ch, id, input, output);

    public (string fw, string dll, string api) ReadVersion(uint dev)
    {
        if (_version == null) return ("", "", "");
        var a = stackalloc byte[80]; var b = stackalloc byte[80]; var c = stackalloc byte[80];
        if (_version(dev, a, b, c) != 0) return ("", "", "");
        return (Marshal.PtrToStringAnsi((IntPtr)a) ?? "", Marshal.PtrToStringAnsi((IntPtr)b) ?? "", Marshal.PtrToStringAnsi((IntPtr)c) ?? "");
    }

    public void Dispose() { if (_lib != IntPtr.Zero) NativeLibrary.Free(_lib); }
}

public sealed class J2534Exception : Exception
{
    public int Code { get; }
    public J2534Exception(int code, string msg) : base(msg) { Code = code; }
}
