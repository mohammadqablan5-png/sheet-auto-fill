using Me17.Core.Engine;
using Me17.Core.IsoTp;

namespace Me17.Core.Protocols.Kwp2000;

/// <summary>KWP2000 (ISO 14230-3 services carried on ISO 15765 / CAN).</summary>
public static class Kwp
{
    public const byte StartDiagnosticSession = 0x10;
    public const byte EcuReset = 0x11;
    public const byte ClearDiagnosticInformation = 0x14;
    public const byte ReadStatusOfDtc = 0x17;
    public const byte ReadDtcByStatus = 0x18;
    public const byte ReadEcuIdentification = 0x1A;
    public const byte ReadDataByLocalId = 0x21;
    public const byte ReadDataByCommonId = 0x22;
    public const byte ReadMemoryByAddress = 0x23;
    public const byte SecurityAccess = 0x27;
    public const byte StartRoutineByLocalId = 0x31;
    public const byte StopRoutineByLocalId = 0x32;
    public const byte RequestRoutineResultsByLocalId = 0x33;
    public const byte RequestDownload = 0x34;
    public const byte RequestUpload = 0x35;
    public const byte TransferData = 0x36;
    public const byte RequestTransferExit = 0x37;
    public const byte WriteDataByLocalId = 0x3B;
    public const byte WriteMemoryByAddress = 0x3D;
    public const byte TesterPresent = 0x3E;
    public const byte AccessTimingParameters = 0x83;
    public const byte ControlDtcSetting = 0x85;

    public static readonly IReadOnlyDictionary<byte, string> Services = new Dictionary<byte, string>
    {
        [0x10] = "StartDiagnosticSession", [0x11] = "ECUReset", [0x12] = "ReadFreezeFrameData",
        [0x13] = "ReadDiagnosticTroubleCodes", [0x14] = "ClearDiagnosticInformation", [0x17] = "ReadStatusOfDTC",
        [0x18] = "ReadDTCByStatus", [0x1A] = "ReadECUIdentification", [0x20] = "StopDiagnosticSession",
        [0x21] = "ReadDataByLocalIdentifier", [0x22] = "ReadDataByCommonIdentifier", [0x23] = "ReadMemoryByAddress",
        [0x26] = "SetDataRates", [0x27] = "SecurityAccess", [0x28] = "DisableNormalMessageTransmission",
        [0x29] = "EnableNormalMessageTransmission", [0x2C] = "DynamicallyDefineLocalIdentifier",
        [0x2E] = "WriteDataByCommonIdentifier", [0x2F] = "InputOutputControlByCommonIdentifier",
        [0x30] = "InputOutputControlByLocalIdentifier", [0x31] = "StartRoutineByLocalIdentifier",
        [0x32] = "StopRoutineByLocalIdentifier", [0x33] = "RequestRoutineResultsByLocalIdentifier",
        [0x34] = "RequestDownload", [0x35] = "RequestUpload", [0x36] = "TransferData", [0x37] = "RequestTransferExit",
        [0x38] = "StartRoutineByAddress", [0x3B] = "WriteDataByLocalIdentifier", [0x3D] = "WriteMemoryByAddress",
        [0x3E] = "TesterPresent", [0x81] = "StartCommunication", [0x82] = "StopCommunication",
        [0x83] = "AccessTimingParameters", [0x85] = "ControlDTCSetting", [0x86] = "ResponseOnEvent",
    };

    public static readonly IReadOnlyDictionary<byte, string> Nrcs = new Dictionary<byte, string>
    {
        [0x10] = "generalReject", [0x11] = "serviceNotSupported", [0x12] = "subFunctionNotSupported-invalidFormat",
        [0x21] = "busy-repeatRequest", [0x22] = "conditionsNotCorrect-requestSequenceError", [0x23] = "routineNotComplete",
        [0x31] = "requestOutOfRange", [0x33] = "securityAccessDenied", [0x35] = "invalidKey",
        [0x36] = "exceedNumberOfAttempts", [0x37] = "requiredTimeDelayNotExpired", [0x40] = "downloadNotAccepted",
        [0x41] = "improperDownloadType", [0x42] = "canNotDownloadToSpecifiedAddress",
        [0x43] = "canNotDownloadNumberOfBytesRequested", [0x50] = "uploadNotAccepted", [0x51] = "improperUploadType",
        [0x52] = "canNotUploadFromSpecifiedAddress", [0x53] = "canNotUploadNumberOfBytesRequested",
        [0x71] = "transferSuspended", [0x72] = "transferAborted / generalProgrammingFailure",
        [0x74] = "illegalAddressInBlockTransfer", [0x75] = "illegalByteCountInBlockTransfer",
        [0x76] = "illegalBlockTransferType", [0x77] = "blockTransferDataChecksumError",
        [0x78] = "requestCorrectlyReceived-responsePending", [0x79] = "incorrectByteCountDuringBlockTransfer",
        [0x80] = "serviceNotSupportedInActiveDiagnosticMode",
    };

    public static string ServiceName(byte sid)
    {
        if (Services.TryGetValue(sid, out var n)) return n;
        if (sid is >= 0x01 and <= 0x0A) return Obd2Name(sid);
        if (sid is >= 0x41 and <= 0x4A) return Obd2Name((byte)(sid - 0x40)) + " +RSP";
        if (sid == 0x7F) return "NegativeResponse";
        if (sid >= 0x40 && Services.TryGetValue((byte)(sid - 0x40), out var p)) return p + " +RSP";
        return $"Unknown 0x{sid:X2}";
    }

    private static string Obd2Name(byte mode) => Protocols.Obd2.Obd2.ModeName(mode);

    public static string NrcName(byte nrc) =>
        Nrcs.TryGetValue(nrc, out var n) ? n : nrc >= 0x90 && nrc <= 0xF9 ? "manufacturerSpecific" : "reserved";

    /// <summary>KWP2000 ReadDTCByStatus (18) response: 58 N [hi lo status]*N.</summary>
    public static (int declared, List<(ushort code, byte status)> dtcs, string? consistency) ParseDtcResponse(byte[] rsp)
    {
        if (rsp.Length < 2 || rsp[0] != 0x58) throw new FormatException("Not a ReadDTCByStatus positive response (0x58).");
        int n = rsp[1];
        var list = new List<(ushort, byte)>();
        int body = rsp.Length - 2;
        for (int i = 2; i + 2 < rsp.Length; i += 3)
            list.Add(((ushort)((rsp[i] << 8) | rsp[i + 1]), rsp[i + 2]));
        string? consistency = null;
        if (body % 3 != 0) consistency = $"Response body length {body} is not a multiple of 3 (trailing {body % 3} byte(s)).";
        else if (list.Count != n) consistency = $"ECU declared {n} DTC(s) but the response carries {list.Count}.";
        return (n, list, consistency);
    }
}

public sealed class Kwp2000Client : DiagnosticClient
{
    public Kwp2000Client(IsoTpLink link, TraceLog log, DiagTiming? timing = null) : base(link, log, timing) { }
    public override string ProtocolName => "KWP2000";
    public override string DescribeNrc(byte nrc) => Kwp.NrcName(nrc);
    public override string DescribeService(byte sid) => Kwp.ServiceName(sid);
}
