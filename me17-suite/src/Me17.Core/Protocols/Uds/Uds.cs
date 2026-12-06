using Me17.Core.Engine;
using Me17.Core.IsoTp;

namespace Me17.Core.Protocols.Uds;

/// <summary>UDS (ISO 14229). Not used by ME17.9.11.1 in the captures — provided for future ECU profiles.</summary>
public static class Uds
{
    public static readonly IReadOnlyDictionary<byte, string> Services = new Dictionary<byte, string>
    {
        [0x10] = "DiagnosticSessionControl", [0x11] = "ECUReset", [0x14] = "ClearDiagnosticInformation",
        [0x19] = "ReadDTCInformation", [0x22] = "ReadDataByIdentifier", [0x23] = "ReadMemoryByAddress",
        [0x24] = "ReadScalingDataByIdentifier", [0x27] = "SecurityAccess", [0x28] = "CommunicationControl",
        [0x29] = "Authentication", [0x2A] = "ReadDataByPeriodicIdentifier", [0x2C] = "DynamicallyDefineDataIdentifier",
        [0x2E] = "WriteDataByIdentifier", [0x2F] = "InputOutputControlByIdentifier", [0x31] = "RoutineControl",
        [0x34] = "RequestDownload", [0x35] = "RequestUpload", [0x36] = "TransferData", [0x37] = "RequestTransferExit",
        [0x38] = "RequestFileTransfer", [0x3D] = "WriteMemoryByAddress", [0x3E] = "TesterPresent",
        [0x85] = "ControlDTCSetting", [0x86] = "ResponseOnEvent", [0x87] = "LinkControl",
    };

    public static readonly IReadOnlyDictionary<byte, string> Nrcs = new Dictionary<byte, string>
    {
        [0x10] = "generalReject", [0x11] = "serviceNotSupported", [0x12] = "subFunctionNotSupported",
        [0x13] = "incorrectMessageLengthOrInvalidFormat", [0x14] = "responseTooLong", [0x21] = "busyRepeatRequest",
        [0x22] = "conditionsNotCorrect", [0x24] = "requestSequenceError", [0x25] = "noResponseFromSubnetComponent",
        [0x26] = "failurePreventsExecutionOfRequestedAction", [0x31] = "requestOutOfRange",
        [0x33] = "securityAccessDenied", [0x35] = "invalidKey", [0x36] = "exceedNumberOfAttempts",
        [0x37] = "requiredTimeDelayNotExpired", [0x70] = "uploadDownloadNotAccepted", [0x71] = "transferDataSuspended",
        [0x72] = "generalProgrammingFailure", [0x73] = "wrongBlockSequenceCounter",
        [0x78] = "requestCorrectlyReceived-ResponsePending", [0x7E] = "subFunctionNotSupportedInActiveSession",
        [0x7F] = "serviceNotSupportedInActiveSession", [0x92] = "voltageTooHigh", [0x93] = "voltageTooLow",
    };

    public static string ServiceName(byte sid)
    {
        if (Services.TryGetValue(sid, out var n)) return n;
        if (sid == 0x7F) return "NegativeResponse";
        if (sid >= 0x40 && Services.TryGetValue((byte)(sid - 0x40), out var p)) return p + " +RSP";
        return $"Unknown 0x{sid:X2}";
    }

    public static string NrcName(byte nrc) => Nrcs.TryGetValue(nrc, out var n) ? n : "reserved/manufacturer";
}

public sealed class UdsClient : DiagnosticClient
{
    public UdsClient(IsoTpLink link, TraceLog log, DiagTiming? timing = null) : base(link, log, timing) { }
    public override string ProtocolName => "UDS";
    public override string DescribeNrc(byte nrc) => Uds.NrcName(nrc);
    public override string DescribeService(byte sid) => Uds.ServiceName(sid);
}
