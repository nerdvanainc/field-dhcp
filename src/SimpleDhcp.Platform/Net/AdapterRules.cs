using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

/// <summary>어댑터 판정 규칙. OS 호출이 없어 그대로 시험한다.</summary>
internal static partial class AdapterRules
{
    // Linux 인터페이스 이름. vEthernet(Windows)이 veth로 잡히지 않게 제외한다
    [GeneratedRegex(@"^(veth(?!ernet)|docker|br-|virbr|utun|tun\d|tap\d|vmnet|vboxnet|wg\d|tailscale|zt[a-z0-9]{8}$|cni|flannel)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VirtualName();

    [GeneratedRegex(@"virtual|wsl|vmware|virtualbox|\btap-|wireguard|wintun|tailscale|zerotier|openvpn|\bvpn\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VirtualProduct();

    /// <param name="hasHardware">Linux의 /sys/class/net/x/device 유무. 알 수 없으면 null.</param>
    public static bool IsVirtual(string name, string description, bool hasGateway, bool? hasHardware)
    {
        // 외부 가상 스위치를 만들면 실제 LAN의 주소와 게이트웨이가 Hyper-V vEthernet으로 옮겨 간다
        if (hasGateway && description.StartsWith("Hyper-V Virtual Ethernet", StringComparison.OrdinalIgnoreCase))
            return false;
        if (VirtualName().IsMatch(name) || VirtualProduct().IsMatch(name) || VirtualProduct().IsMatch(description)) return true;
        // 실제 랜 포트를 묶은 bridge(게이트웨이 있음)는 남긴다
        return hasHardware == false && !hasGateway;
    }

    /// <summary>OS는 모르는 속도를 -1이나 0으로 알린다.</summary>
    public static long? LinkSpeed(bool up, long speed) => up && speed > 0 ? speed : null;

    public static bool IsEthernetOrWireless(NetworkInterfaceType type) => type is
        NetworkInterfaceType.Ethernet or NetworkInterfaceType.Ethernet3Megabit or NetworkInterfaceType.GigabitEthernet
        or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.Wireless80211;

    /// <param name="wireless">Linux는 무선도 Ethernet으로 보일 수 있어 sysfs로 따로 확인한다.</param>
    public static bool IsWired(NetworkInterfaceType type, bool wireless, string description)
        => IsEthernetOrWireless(type) && type != NetworkInterfaceType.Wireless80211 && !wireless
           && !description.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase);

    public static AddressOrigin Origin(IPAddress? address, bool fromDhcp)
    {
        if (address is null) return AddressOrigin.None;
        var b = address.GetAddressBytes();
        if (b[0] == 169 && b[1] == 254) return AddressOrigin.LinkLocal;
        return fromDhcp ? AddressOrigin.Dhcp : AddressOrigin.Static;
    }

    /// <summary>
    /// 대표 주소 하나를 고른다. 임시 주소와 DHCP 주소가 함께 있으면 "다른 서버가 있는 망"을 놓치지 않게 DHCP를 앞세운다.
    /// </summary>
    public static (IPAddress? Address, int PrefixLength, AddressOrigin Origin) SelectAddress(
        IReadOnlyList<(IPAddress Address, int Prefix, bool Dhcp)> addresses)
    {
        var best = addresses
            .Select(a => (a.Address, a.Prefix, Origin: Origin(a.Address, a.Dhcp)))
            .OrderBy(a => a.Origin switch { AddressOrigin.Dhcp => 0, AddressOrigin.Static => 1, _ => 2 })
            .FirstOrDefault();
        return best.Address is null ? (null, 0, AddressOrigin.None) : best;
    }
}
