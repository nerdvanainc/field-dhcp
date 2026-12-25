using System.Net.NetworkInformation;

namespace SimpleDhcp.Platform.Tests;

public class AdapterRulesTests
{
    [Theory]
    [InlineData(null, false, AddressOrigin.None)]
    [InlineData("169.254.3.4", false, AddressOrigin.LinkLocal)]
    [InlineData("169.254.3.4", true, AddressOrigin.LinkLocal)]
    [InlineData("192.0.2.10", true, AddressOrigin.Dhcp)]
    [InlineData("192.0.2.10", false, AddressOrigin.Static)]
    public void 주소_출처(string? address, bool dhcp, AddressOrigin expected)
        => Assert.Equal(expected, AdapterRules.Origin(address is null ? null : IPAddress.Parse(address), dhcp));

    [Theory]
    [InlineData(true, 100_000_000L, 100_000_000L)]
    [InlineData(true, 1_000_000_000L, 1_000_000_000L)]
    [InlineData(true, -1L, null)]
    [InlineData(true, 0L, null)]
    [InlineData(false, 100_000_000L, null)]
    public void 링크_속도는_연결된_때의_양수만_쓴다(bool up, long speed, long? expected)
        => Assert.Equal(expected, AdapterRules.LinkSpeed(up, speed));

    [Fact]
    public void 대표_주소는_DHCP_고정_링크로컬_순서다()
    {
        (IPAddress, int, bool) link = (IPAddress.Parse("169.254.1.1"), 16, false);
        (IPAddress, int, bool) fixedAddress = (IPAddress.Parse("192.0.2.5"), 24, false);
        (IPAddress, int, bool) leased = (IPAddress.Parse("198.51.100.5"), 24, true);
        Assert.Equal(AddressOrigin.Dhcp, AdapterRules.SelectAddress([link, fixedAddress, leased]).Origin);
        Assert.Equal(IPAddress.Parse("192.0.2.5"), AdapterRules.SelectAddress([link, fixedAddress]).Address);
        Assert.Equal(AddressOrigin.LinkLocal, AdapterRules.SelectAddress([link]).Origin);
        var none = AdapterRules.SelectAddress([]);
        Assert.Equal((null, 0, AddressOrigin.None), (none.Address, none.PrefixLength, none.Origin));
    }

    [Theory]
    [InlineData(NetworkInterfaceType.Ethernet, false, "Realtek USB 2.5GbE", true)]
    [InlineData(NetworkInterfaceType.GigabitEthernet, false, "Intel", true)]
    [InlineData(NetworkInterfaceType.Ethernet, true, "wlan", false)]
    [InlineData(NetworkInterfaceType.Wireless80211, false, "Wi-Fi", false)]
    [InlineData(NetworkInterfaceType.Ethernet, false, "Bluetooth Device (Personal Area Network)", false)]
    public void 유선_판정(NetworkInterfaceType type, bool wirelessDir, string description, bool expected)
        => Assert.Equal(expected, AdapterRules.IsWired(type, wirelessDir, description));

    [Theory]
    [InlineData("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", false, null, true)]
    [InlineData("vEthernet (LAN)", "Hyper-V Virtual Ethernet Adapter", true, null, false)]
    [InlineData("docker0", "docker0", false, false, true)]
    [InlineData("eth0", "eth0", false, true, false)]
    [InlineData("dummy0", "dummy0", false, false, true)]
    [InlineData("br0", "br0", true, false, false)]
    [InlineData("Ethernet", "Intel Ethernet", false, null, false)]
    public void 가상_판정(string name, string description, bool gateway, bool? hardware, bool expected)
        => Assert.Equal(expected, AdapterRules.IsVirtual(name, description, gateway, hardware));

    [Fact]
    public void ip_출력에서_주소와_dynamic과_label을_읽는다()
    {
        const string text = "1: lo    inet 127.0.0.1/8 scope host lo\\       valid_lft forever preferred_lft forever\n"
            + "2: eth0    inet 192.0.2.7/24 brd 192.0.2.255 scope global dynamic eth0\\       valid_lft 80000sec preferred_lft 80000sec\n"
            + "2: eth0    inet 192.168.100.1/24 scope global eth0:s\\       valid_lft forever preferred_lft forever\n"
            + "garbage\n";
        var list = IpOutput.Parse(text);
        Assert.Equal(3, list.Count);
        Assert.True(list[1].Dynamic);
        Assert.Equal(("eth0", IPAddress.Parse("192.168.100.1"), 24, false, "eth0:s"),
            (list[2].Device, list[2].Address, list[2].PrefixLength, list[2].Dynamic, list[2].Label));
    }

    [Fact]
    public void 실제_어댑터_목록을_읽는다()
    {
        using var provider = PlatformServices.CreateAdapterProvider();
        foreach (var a in provider.GetAdapters())
        {
            Assert.NotEmpty(a.Id);
            Assert.Equal(a.Address is null, a.Origin == AddressOrigin.None);
            if (a.Address is not null) Assert.Contains(a.Address, a.Addresses);
        }
    }
}
