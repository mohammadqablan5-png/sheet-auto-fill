using System.Diagnostics;
using Me17.Core.Can;
using Me17.Core.Engine;

namespace Me17.Core.Protocols.Ccp;

public enum ByteOrder { BigEndian, LittleEndian }

/// <summary>CAN Calibration Protocol 2.1 definitions.</summary>
public static class Ccp
{
    public const byte Connect = 0x01, SetMta = 0x02, Dnload = 0x03, Upload = 0x04, Test = 0x05, StartStop = 0x06,
        Disconnect = 0x07, StartStopAll = 0x08, GetActiveCalPage = 0x09, SetSStatus = 0x0C, GetSStatus = 0x0D,
        BuildChksum = 0x0E, ShortUp = 0x0F, ClearMemory = 0x10, SelectCalPage = 0x11, GetSeed = 0x12, Unlock = 0x13,
        GetDaqSize = 0x14, SetDaqPtr = 0x15, WriteDaq = 0x16, ExchangeId = 0x17, Program = 0x18, Move = 0x19,
        GetCcpVersion = 0x1B, DiagService = 0x20, ActionService = 0x21, Program6 = 0x22, Dnload6 = 0x23;

    public const byte PidCrm = 0xFF, PidEvent = 0xFE;

    public static readonly IReadOnlyDictionary<byte, string> Commands = new Dictionary<byte, string>
    {
        [0x01] = "CONNECT", [0x02] = "SET_MTA", [0x03] = "DNLOAD", [0x04] = "UPLOAD", [0x05] = "TEST",
        [0x06] = "START_STOP", [0x07] = "DISCONNECT", [0x08] = "START_STOP_ALL", [0x09] = "GET_ACTIVE_CAL_PAGE",
        [0x0C] = "SET_S_STATUS", [0x0D] = "GET_S_STATUS", [0x0E] = "BUILD_CHKSUM", [0x0F] = "SHORT_UP",
        [0x10] = "CLEAR_MEMORY", [0x11] = "SELECT_CAL_PAGE", [0x12] = "GET_SEED", [0x13] = "UNLOCK",
        [0x14] = "GET_DAQ_SIZE", [0x15] = "SET_DAQ_PTR", [0x16] = "WRITE_DAQ", [0x17] = "EXCHANGE_ID",
        [0x18] = "PROGRAM", [0x19] = "MOVE", [0x1B] = "GET_CCP_VERSION", [0x20] = "DIAG_SERVICE",
        [0x21] = "ACTION_SERVICE", [0x22] = "PROGRAM_6", [0x23] = "DNLOAD_6",
    };

    /// <summary>Commands that modify ECU memory. Never sent unless the write gate is open.</summary>
    public static readonly IReadOnlySet<byte> MemoryModifying = new HashSet<byte> { Dnload, Dnload6, ClearMemory, Program, Program6, Move };

    public static readonly IReadOnlyDictionary<byte, string> Errors = new Dictionary<byte, string>
    {
        [0x00] = "acknowledge", [0x01] = "DAQ processor overload", [0x10] = "command processor busy",
        [0x11] = "DAQ processor busy", [0x12] = "internal timeout", [0x18] = "key request", [0x19] = "session status request",
        [0x20] = "cold start request", [0x21] = "cal. data init. request", [0x22] = "DAQ list init. request",
        [0x23] = "code update request", [0x30] = "unknown command", [0x31] = "command syntax",
        [0x32] = "parameter(s) out of range", [0x33] = "access denied", [0x34] = "overload", [0x35] = "access locked",
        [0x36] = "resource/function not available",
    };

    public static string CommandName(byte c) => Commands.TryGetValue(c, out var n) ? n : $"CMD_0x{c:X2}";
    public static string ErrorName(byte e) => Errors.TryGetValue(e, out var n) ? n : $"error 0x{e:X2}";

    public static uint ReadU32(ReadOnlySpan<byte> b, ByteOrder o) => o == ByteOrder.BigEndian
        ? (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3])
        : (uint)(b[3] << 24 | b[2] << 16 | b[1] << 8 | b[0]);

    public static void WriteU32(Span<byte> b, uint v, ByteOrder o)
    {
        if (o == ByteOrder.BigEndian) { b[0] = (byte)(v >> 24); b[1] = (byte)(v >> 16); b[2] = (byte)(v >> 8); b[3] = (byte)v; }
        else { b[3] = (byte)(v >> 24); b[2] = (byte)(v >> 16); b[1] = (byte)(v >> 8); b[0] = (byte)v; }
    }

    /// <summary>Human readable decode of a CRO (master → slave) frame.</summary>
    public static string DescribeCro(ReadOnlySpan<byte> d, ByteOrder order)
    {
        if (d.Length < 2) return "short CRO";
        var name = CommandName(d[0]);
        string args = d[0] switch
        {
            Connect or Disconnect when d.Length >= 6 => d[0] == Disconnect
                ? $"{(d[2] == 1 ? "end of session" : "temporary")}, station 0x{d[4] | d[5] << 8:X4}"
                : $"station 0x{d[2] | d[3] << 8:X4}",
            SetMta when d.Length >= 8 => $"MTA{d[2]} ext {d[3]:X2} addr 0x{ReadU32(d.Slice(4, 4), order):X8}",
            Upload when d.Length >= 3 => $"{d[2]} byte(s)",
            ShortUp when d.Length >= 8 => $"{d[2]} byte(s) @ ext {d[3]:X2} 0x{ReadU32(d.Slice(4, 4), order):X8}",
            Dnload or Program when d.Length >= 3 => $"{d[2]} byte(s)",
            BuildChksum or ClearMemory or Move when d.Length >= 6 => $"size 0x{ReadU32(d.Slice(2, 4), order):X8}",
            GetSeed when d.Length >= 3 => $"resource 0x{d[2]:X2}",
            GetCcpVersion when d.Length >= 4 => $"v{d[2]}.{d[3]}",
            _ => "",
        };
        return $"{name} ctr={d[1]:X2} {args}".TrimEnd();
    }
}

public sealed record CcpReply(byte Pid, byte Err, byte Ctr, byte[] Data, double ElapsedMs)
{
    public bool Ok => Err == 0x00;
}

/// <summary>Active CCP master. One CRO outstanding at a time; every DTO counter is checked.</summary>
public sealed class CcpClient
{
    private readonly CanEngine _can;
    private readonly TraceLog _log;
    private byte _ctr;
    public uint CroId { get; }
    public uint DtoId { get; }
    public ByteOrder AddressOrder { get; set; }
    public int TimeoutMs { get; set; } = 250;
    public int Retries { get; set; } = 3;
    public bool TraceEachCommand { get; set; } = true;
    public bool Connected { get; private set; }
    /// <summary>Set by the programming engine only; until then DNLOAD/PROGRAM/CLEAR_MEMORY/MOVE are refused.</summary>
    public bool MemoryWriteAllowed { get; set; }

    public CcpClient(CanEngine can, TraceLog log, uint croId, uint dtoId, ByteOrder order)
    {
        _can = can; _log = log; CroId = croId; DtoId = dtoId; AddressOrder = order;
        _can.Subscribe(dtoId);
    }

    /// <param name="allowRetry">False for commands that auto-increment the MTA (UPLOAD, DNLOAD): repeating them
    /// after a lost reply would skip data, so the caller re-sets the MTA instead.</param>
    public CcpReply Command(byte cmd, ReadOnlySpan<byte> args, CancellationToken ct = default, bool allowRetry = true)
    {
        if (Ccp.MemoryModifying.Contains(cmd) && !MemoryWriteAllowed)
            throw new OperationException("WRITE_LOCKED", $"CCP {Ccp.CommandName(cmd)} blocked: memory write gate is closed.");
        var cro = new byte[8];
        cro[0] = cmd;
        args.CopyTo(cro.AsSpan(2));
        Exception? last = null;
        int retries = allowRetry ? Retries : 0;
        for (int attempt = 0; attempt <= retries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            cro[1] = ++_ctr;
            _can.Flush(DtoId);
            var sw = Stopwatch.StartNew();
            if (TraceEachCommand) _log.Write(TraceKind.Protocol, "CCP", cmd == Ccp.Unlock
                ? $">> {Hex.FormatCcpRedacted(cmd, cro, false)}   [UNLOCK ctr={cro[1]:X2}]"
                : $">> {Hex.Format(cro)}   [{Ccp.DescribeCro(cro, AddressOrder)}]");
            _can.Send(CroId, cro);
            while (sw.ElapsedMilliseconds < TimeoutMs)
            {
                var f = _can.Receive(DtoId, Math.Max(1, TimeoutMs - (int)sw.ElapsedMilliseconds));
                if (f == null) break;
                var d = f.Data;
                if (d.Length < 3 || d[0] != Ccp.PidCrm) continue; // DAQ / event messages are not command replies
                if (d[2] != cro[1])
                {
                    _log.Warn("CCP", $"DTO counter mismatch: expected {cro[1]:X2}, got {d[2]:X2} — stale reply discarded");
                    continue;
                }
                var reply = new CcpReply(d[0], d[1], d[2], d.Length > 3 ? d[3..] : Array.Empty<byte>(), sw.Elapsed.TotalMilliseconds);
                if (TraceEachCommand || !reply.Ok)
                    _log.Write(reply.Ok ? TraceKind.Protocol : TraceKind.Warning, "CCP", $"<< {Hex.FormatCcpRedacted(cmd, d, true)}   [{Ccp.ErrorName(d[1])}]");
                if (reply.Err is 0x10 or 0x11) { Thread.Sleep(10); last = new OperationException("CCP_BUSY", Ccp.ErrorName(reply.Err)); goto retry; }
                return reply;
            }
            last = new OperationException("CCP_TIMEOUT", $"No CCP reply to {Ccp.CommandName(cmd)} within {TimeoutMs} ms");
            _log.Warn("CCP", last.Message + (attempt < retries ? " — retrying" : ""));
        retry:;
        }
        throw last!;
    }

    private static void Ensure(CcpReply r, string what)
    {
        if (!r.Ok) throw new OperationException($"CCP_ERR_{r.Err:X2}", $"CCP {what} failed: {Ccp.ErrorName(r.Err)}");
    }

    public void ConnectTo(ushort station, CancellationToken ct = default)
    {
        var r = Command(Ccp.Connect, new byte[] { (byte)station, (byte)(station >> 8) }, ct);
        Ensure(r, "CONNECT");
        Connected = true;
    }

    public (byte main, byte release) GetVersion(CancellationToken ct = default)
    {
        var r = Command(Ccp.GetCcpVersion, new byte[] { 2, 1 }, ct);
        Ensure(r, "GET_CCP_VERSION");
        return (r.Data.Length > 0 ? r.Data[0] : (byte)0, r.Data.Length > 1 ? r.Data[1] : (byte)0);
    }

    public byte[] ExchangeId(CancellationToken ct = default)
    {
        var r = Command(Ccp.ExchangeId, ReadOnlySpan<byte>.Empty, ct);
        Ensure(r, "EXCHANGE_ID");
        return r.Data;
    }

    public (bool protectedRes, byte[] seed) GetSeed(byte resource, CancellationToken ct = default)
    {
        var r = Command(Ccp.GetSeed, new[] { resource }, ct);
        Ensure(r, "GET_SEED");
        return (r.Data.Length > 0 && r.Data[0] != 0, r.Data.Length > 1 ? r.Data[1..] : Array.Empty<byte>());
    }

    public byte Unlock(byte[] key, CancellationToken ct = default)
    {
        if (key.Length > 6) throw new ArgumentException("CCP key is at most 6 bytes");
        var r = Command(Ccp.Unlock, key, ct);
        Ensure(r, "UNLOCK");
        return r.Data.Length > 0 ? r.Data[0] : (byte)0;
    }

    public void SetMta(byte mta, byte ext, uint address, CancellationToken ct = default)
    {
        var a = new byte[6];
        a[0] = mta; a[1] = ext;
        Ccp.WriteU32(a.AsSpan(2), address, AddressOrder);
        Ensure(Command(Ccp.SetMta, a, ct), "SET_MTA");
    }

    public byte[] Upload(byte size, CancellationToken ct = default)
    {
        if (size is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(size));
        var r = Command(Ccp.Upload, new[] { size }, ct, allowRetry: false);
        Ensure(r, "UPLOAD");
        if (r.Data.Length < size) throw new OperationException("CCP_SHORT", $"UPLOAD returned {r.Data.Length} of {size} bytes");
        return r.Data[..size];
    }

    public void Disconnect(ushort station, bool endOfSession = true)
    {
        try
        {
            Command(Ccp.Disconnect, new byte[] { (byte)(endOfSession ? 1 : 0), 0, (byte)station, (byte)(station >> 8) });
        }
        catch (Exception ex) { _log.Warn("CCP", "DISCONNECT: " + ex.Message); }
        Connected = false;
    }

    /// <summary>
    /// Reads <paramref name="length"/> bytes with SET_MTA + UPLOAD(5). On a lost reply the MTA is re-set
    /// to the first unconfirmed byte (the MTA state on the ECU is unknown after a lost reply).
    /// </summary>
    public byte[] ReadMemory(uint address, int length, byte ext, Action<long, long>? progress, CancellationToken ct)
    {
        var buf = new byte[length];
        int pos = 0;
        bool mtaValid = false;
        var trace = TraceEachCommand;
        TraceEachCommand = false; // 200k+ transactions: only errors are traced
        try
        {
            while (pos < length)
            {
                ct.ThrowIfCancellationRequested();
                if (!mtaValid) { SetMta(0, ext, address + (uint)pos, ct); mtaValid = true; }
                byte n = (byte)Math.Min(5, length - pos);
                try
                {
                    var d = Upload(n, ct);
                    Array.Copy(d, 0, buf, pos, n);
                    pos += n;
                }
                catch (OperationException ex) when (ex.Code is "CCP_TIMEOUT" or "CCP_SHORT")
                {
                    _log.Warn("CCP", $"Upload at 0x{address + (uint)pos:X8} failed ({ex.Message}); re-synchronising MTA");
                    mtaValid = false;
                }
                if ((pos & 0x3FF) < 5) progress?.Invoke(pos, length);
            }
            progress?.Invoke(length, length);
            return buf;
        }
        finally { TraceEachCommand = trace; }
    }
}
