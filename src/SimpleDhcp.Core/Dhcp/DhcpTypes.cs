using System.Net;

namespace SimpleDhcp.Core.Dhcp;

public enum DhcpMessageType : byte { Discover = 1, Offer = 2, Request = 3, Decline = 4, Ack = 5, Nak = 6, Release = 7, Inform = 8 }

/// <summary>요청 하나를 처리한 결과. 보낼 것이 없으면 Reply와 Destination이 null이다.</summary>
public sealed record DhcpOutcome(DhcpMessage? Reply, IPEndPoint? Destination, LeaseEvent? Event);

public enum LeaseEventKind { Granted, Renewed, Released, Declined, PoolExhausted, OtherServerSeen }

public sealed record LeaseEvent(LeaseEventKind Kind, Lease? Lease, IPAddress? OtherServer);
