namespace SimpleDhcp.Core.Services;

public enum ServiceKind { Unknown, Ftp, Ssh, Telnet, Http, Https, Modbus, S7, Rtsp, Mqtt, OpcUa, Vnc, Printer, EtherNetIp }

/// <summary>열린 포트 하나. Confirmed는 응답으로 확인했다는 뜻이고, 아니면 포트 번호로 추정한 것이다.</summary>
public sealed record ServiceInfo(int Port, ServiceKind Kind, bool Confirmed, string? Detail);

public sealed record ScanProgress(int Done, int Total);
