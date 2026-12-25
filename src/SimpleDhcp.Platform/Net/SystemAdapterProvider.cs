using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

/// <summary>.NET의 NetworkInterface로 목록을 만든다. Linux의 DHCP 여부만 ip 명령에서 읽는다.</summary>
internal sealed class SystemAdapterProvider : IAdapterProvider
{
    private readonly Debouncer _debouncer;
    private readonly ICommandRunner _runner;
    private int _disposed;

    public event Action? Changed;

    public SystemAdapterProvider(ICommandRunner runner)
    {
        _runner = runner;
        _debouncer = new Debouncer(TimeSpan.FromSeconds(1), () => Changed?.Invoke(), TimeProvider.System);
        try
        {
            NetworkChange.NetworkAddressChanged += OnAddressChanged;
            NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException)
        {
            System.Diagnostics.Trace.TraceWarning("Network change notification unavailable: {0}", e.Message);
        }
    }

    public IReadOnlyList<AdapterInfo> GetAdapters()
    {
        var result = new List<AdapterInfo>();
        NetworkInterface[] all;
        try
        {
            all = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            return result;
        }

        var dynamic = LinuxDynamicAddresses();
        foreach (var nic in all)
        {
            try
            {
                if (!AdapterRules.IsEthernetOrWireless(nic.NetworkInterfaceType)) continue;
                var mac = nic.GetPhysicalAddress().GetAddressBytes();
                if (mac.Length != 6) continue;
                var properties = nic.GetIPProperties();
                var index = properties.GetIPv4Properties().Index;
                var hasGateway = properties.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));

                bool wireless = false;
                bool? hardware = null;
                if (OperatingSystem.IsLinux())
                {
                    var sys = $"/sys/class/net/{nic.Name}";
                    wireless = Directory.Exists(sys + "/wireless") || Directory.Exists(sys + "/phy80211");
                    hardware = Directory.Exists(sys + "/device");
                }

                var addresses = new List<(IPAddress, int, bool)>();
                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(unicast.Address)) continue;
                    var prefix = 0;
                    foreach (var b in unicast.IPv4Mask.GetAddressBytes()) prefix += BitOperations.PopCount(b);
                    var fromDhcp = OperatingSystem.IsWindows()
                        ? unicast.PrefixOrigin == PrefixOrigin.Dhcp
                        : dynamic.Contains((nic.Name, unicast.Address));
                    addresses.Add((unicast.Address, prefix, fromDhcp));
                }
                var (address, length, origin) = AdapterRules.SelectAddress(addresses);

                result.Add(new AdapterInfo(nic.Id, nic.Name, nic.Description, index, MacAddress.FromBytes(mac),
                    nic.OperationalStatus == OperationalStatus.Up,
                    AdapterRules.IsWired(nic.NetworkInterfaceType, wireless, nic.Description),
                    AdapterRules.IsVirtual(nic.Name, nic.Description, hasGateway, hardware),
                    hasGateway, origin, address, length)
                {
                    Addresses = addresses.Select(a => a.Item1).ToArray(),
                    LinkSpeed = Speed(nic),
                });
            }
            catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException)
            {
                // 조회 중에 사라졌거나 IPv4가 꺼진 어댑터 하나 때문에 나머지를 버리지 않는다
            }
        }
        return result;
    }

    private static long? Speed(NetworkInterface nic)
    {
        try
        {
            return AdapterRules.LinkSpeed(nic.OperationalStatus == OperationalStatus.Up, nic.Speed);
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or IOException)
        {
            return null; // 속도를 몰라도 어댑터는 쓸 수 있다
        }
    }

    private HashSet<(string, IPAddress)> LinuxDynamicAddresses()
    {
        if (!OperatingSystem.IsLinux() || SystemTools.FindLinux("ip") is not { } ip) return [];
        try
        {
            var run = _runner.RunAsync(ip, ["-4", "-o", "addr", "show"], CancellationToken.None).GetAwaiter().GetResult();
            return IpOutput.Parse(run.Output).Where(l => l.Dynamic).Select(l => (l.Device, l.Address)).ToHashSet();
        }
        catch (Exception e) when (e is IOException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            System.Diagnostics.Trace.TraceWarning("Cannot read address flags: {0}", e.Message);
            return [];
        }
    }

    private void OnAddressChanged(object? sender, EventArgs e) => _debouncer.Signal();

    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => _debouncer.Signal();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
        _debouncer.Dispose();
    }
}
