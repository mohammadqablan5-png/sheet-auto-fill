using Me17.Core.Evidence;

namespace Me17.Core.Capture;

public sealed record IdStat(uint Id, int Count, double FirstMs, double LastMs, double MinGapMs, double AvgGapMs,
                            Dictionary<int, int> DlcHistogram, string Role, string Protocol, string Sample);

public sealed record DiagTransaction(
    int Index, string Protocol, uint TxId, uint RxId, double RequestMs, int RequestLine, byte[] Request,
    byte[]? Response, double? ResponseMs, double? LatencyMs, double? TotalMs, bool Positive, byte? Nrc, string? NrcText,
    int PendingCount, List<double> PendingTimesMs, string Service, string? Note)
{
    public bool Answered => Response != null;
}

public sealed record CcpTransaction(
    int Index, double CroMs, int CroLine, byte Cmd, byte Ctr, byte[] Cro, byte[]? Dto, double? LatencyMs,
    byte? Err, string Description, string? Issue);

public sealed record Phase(int Index, string Name, string Protocol, double StartMs, double EndMs, int Transactions, string Summary);

public sealed record ProtocolSwitch(double AtMs, string From, string To, int Line);

public sealed record Finding(string Key, string Value, EvidenceStatus Status, string Source, string? Detail = null);

public sealed record TimingStat(string Name, int Count, double MinMs, double AvgMs, double MaxMs);

public sealed record UnknownTraffic(uint Id, int Count, string Sample, int FirstLine, string Reason);

public sealed record NrcEvent(double AtMs, int Line, string Protocol, byte Service, byte Nrc, string Name, string Context);
