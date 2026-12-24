using System.Net;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Core.Tests.Dhcp;

/// <summary>DHCP 시험에서 함께 쓰는 값. 주소는 문서용 대역, MAC은 로컬 관리 주소다.</summary>
internal static class DhcpTestData
{
    public static IPAddress Ip(string text) => IPAddress.Parse(text);
    public static MacAddress Mac(int n) => new(0x02_00_00_00_00_00UL + (ulong)n);

    public static DhcpServerConfig Config(
        string first = "192.0.2.100", string last = "192.0.2.110", string server = "192.0.2.1", int prefix = 24,
        bool gateway = false, string[]? dns = null, Dictionary<MacAddress, IPAddress>? reservations = null)
        => new(Ip(server), prefix, Ip(first), Ip(last), TimeSpan.FromHours(1), gateway,
            (dns ?? []).Select(Ip).ToList(), reservations ?? []);

    public static DhcpMessage Message(
        DhcpMessageType type, MacAddress mac, string? requested = null, string? serverId = null,
        string? ciaddr = null, string? hostName = null)
    {
        var m = new DhcpMessage { Op = 1, Xid = 0x12345678, ClientMac = mac, Type = type };
        if (requested != null) m.Options[50] = Ip(requested).GetAddressBytes();
        if (serverId != null) m.Options[54] = Ip(serverId).GetAddressBytes();
        if (ciaddr != null) m.CiAddr = Ip(ciaddr);
        if (hostName != null) m.Options[12] = System.Text.Encoding.UTF8.GetBytes(hostName);
        return m;
    }
}
