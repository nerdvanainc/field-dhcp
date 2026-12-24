using System.Net;
using System.Net.NetworkInformation;
using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

/// <summary>OS별 구현을 실행 시점에 고른다. Windows와 Linux를 지원한다.</summary>
public static class PlatformServices
{
    private const int ServerPort = 67, ClientPort = 68;
    private static readonly TimeSpan OtherServerWait = TimeSpan.FromSeconds(3);

    public static string DefaultRestorePath => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SimpleDhcp", "restore.json")
        : "/var/lib/simple-dhcp/restore.json";

    public static ICommandRunner CreateCommandRunner() => new CommandRunner();

    public static RestoreStore CreateRestoreStore() => new(DefaultRestorePath, protectDirectory: true);

    public static IAdapterProvider CreateAdapterProvider() => new SystemAdapterProvider(CreateCommandRunner());

    public static IAddressConfigurator CreateAddressConfigurator(ICommandRunner runner)
    {
        if (OperatingSystem.IsWindows())
            return new WindowsAddressConfigurator(new WindowsIpApi(), WindowsIpApi.IsPersistedStatic, Task.Delay);
        if (OperatingSystem.IsLinux())
            return new LinuxAddressConfigurator(runner,
                SystemTools.FindLinux("ip") ?? throw new PlatformNotSupportedException("The ip command was not found"),
                SystemTools.FindLinux("nmcli"));
        throw Unsupported();
    }

    public static IFirewall CreateFirewall(ICommandRunner runner)
    {
        if (OperatingSystem.IsWindows()) return new WindowsFirewall(runner, SystemTools.Netsh, ProgramPath());
        if (OperatingSystem.IsLinux()) return new LinuxFirewall(runner, "/etc/ufw/ufw.conf", SystemTools.FindLinux("systemctl"));
        throw Unsupported();
    }

    /// <summary>서버 주소가 어댑터에 있어야 한다. 67번을 다른 프로그램이 쓰면 SocketException.</summary>
    public static IDhcpTransport CreateTransport(AdapterInfo adapter, IPAddress serverAddress)
        => new DhcpTransport(new DhcpTransportOptions(IPAddress.Any, ServerPort, serverAddress, adapter.Index,
            OperatingSystem.IsLinux() ? adapter.Id : null, OwnMacs(adapter)));

    public static IOtherServerDetector CreateOtherServerDetector(ICommandRunner runner)
    {
        var detector = new OtherServerDetector(a => new UdpProbeSocket(IPAddress.Any, ClientPort,
            new IPEndPoint(IPAddress.Broadcast, ServerPort), a.Index, OperatingSystem.IsLinux() ? a.Id : null), OtherServerWait);
        if (OperatingSystem.IsWindows())
            return new WindowsOtherServerDetector(detector, runner, SystemTools.Netsh, ProgramPath());
        if (OperatingSystem.IsLinux())
            return new LinuxOtherServerDetector(detector, runner, SystemTools.FindLinux("systemctl"));
        throw Unsupported();
    }

    public static IPortOwner CreatePortOwner()
    {
        if (OperatingSystem.IsWindows())
            return new WindowsPortOwner(WindowsPortOwner.ReadUdpTable, WindowsPortOwner.ProcessName);
        if (OperatingSystem.IsLinux())
            return new LinuxPortOwner("/proc", path => new FileInfo(path).LinkTarget);
        throw Unsupported();
    }

    public static IArpProbe CreateArpProbe(AdapterInfo adapter, IPAddress serverAddress)
    {
        if (OperatingSystem.IsWindows())
            return new WindowsArpProbe(address => OperatingSystem.IsWindows() ? WindowsArpProbe.SendArp(address, serverAddress) : null,
                16, TimeSpan.FromMilliseconds(450));
        if (OperatingSystem.IsLinux())
            return new LinuxArpProbe(() => File.ReadAllText("/proc/net/arp"),
                address => LinuxArpProbe.SendDatagram(address, serverAddress, adapter.Id), adapter.Id,
                TimeSpan.FromMilliseconds(450), TimeSpan.FromMilliseconds(50));
        throw Unsupported();
    }

    /// <summary>PC의 모든 랜 MAC. 다른 어댑터를 거쳐 되돌아온 자신의 요청도 거른다.</summary>
    private static HashSet<MacAddress> OwnMacs(AdapterInfo adapter)
    {
        var result = new HashSet<MacAddress> { adapter.Mac };
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            var bytes = nic.GetPhysicalAddress().GetAddressBytes();
            if (bytes.Length == 6) result.Add(MacAddress.FromBytes(bytes));
        }
        return result;
    }

    private static string ProgramPath()
        => Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine the program path");

    private static PlatformNotSupportedException Unsupported() => new("Only Windows and Linux are supported");
}
