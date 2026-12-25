using System.Net;
using System.Net.NetworkInformation;
using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

/// <summary>OS별 구현을 실행 시점에 고른다. Windows와 Linux를 지원한다.</summary>
public static class PlatformServices
{
    private const int ServerPort = 67, ClientPort = 68, TimePort = 123, TftpPort = 69;
    private static readonly TimeSpan OtherServerWait = TimeSpan.FromSeconds(3);
    // Linux의 pkexec는 암호를 입력하는 시간이 필요하다
    private static readonly TimeSpan HelperConnectTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan HelperStopTimeout = TimeSpan.FromSeconds(15);

    public static string DefaultRestorePath => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SimpleDhcp", "restore.json")
        : "/var/lib/simple-dhcp/restore.json";

    /// <summary>같은 프로세스에서 쓰는 서버. 이미 관리자/root여야 한다.</summary>
    public static ServerManager CreateServerManager()
    {
        var runner = CreateCommandRunner();
        // 수신 소켓은 어댑터들이 나누어 쓴다
        var listeners = new DhcpListeners();
        return new ServerManager(new SessionDependencies(
            CreateAdapterProvider(), CreateAddressConfigurator(runner), CreateFirewall(runner),
            CreateOtherServerDetector(runner), CreatePortOwner(), CreateRestoreStore(),
            (adapter, address) => CreateTransport(adapter, address, listeners), CreateArpProbe, TimeProvider.System,
            CreateTimeService(), CreateTimeTransport) { CreateTftpListener = CreateTftpListener });
    }

    /// <summary>
    /// 화면이 쓰는 클라이언트. 처음 시작할 때 이 프로그램을 --helper로 권한을 올려 띄운다.
    /// 프로그램의 시작점은 --helper를 <see cref="HelperHost.RunAsync(string[], HelperOptions?)"/>로 넘겨야 한다.
    /// </summary>
    public static IServerControl CreateServerControl(HelperLaunchMethod method = HelperLaunchMethod.Elevate)
    {
        // sudo로 띄우면 PKEXEC_UID가 없어 현재 사용자를 인자로 넘긴다
        string[] extra = method == HelperLaunchMethod.Sudo && OperatingSystem.IsLinux()
            ? ["--uid", GetUserId().ToString(System.Globalization.CultureInfo.InvariantCulture)] : [];
        var connector = new HelperConnector(() => IpcEndpoint.Listen(), args => ElevatedProcess.Start(method, args),
            HelperConnectTimeout, TimeProvider.System, extra);
        var store = CreateRestoreStore();
        return new RemoteServerControl(connector.ConnectAsync, () => store.Exists, store.FilePath, TimeProvider.System,
            HelperStopTimeout);
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getuid")]
    private static extern uint GetUserId();

    public static ICommandRunner CreateCommandRunner() => new CommandRunner();

    public static IPinger CreatePinger() => new SystemPinger();

    public static INoticeSound CreateNoticeSound(byte[] wav) => NoticeSound.ForThisOS(wav);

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
    private static DhcpTransport CreateTransport(AdapterInfo adapter, IPAddress serverAddress, DhcpListeners listeners)
        => new(new DhcpTransportOptions(IPAddress.Any, ServerPort, serverAddress, adapter.Index,
            OperatingSystem.IsLinux() ? adapter.Id : null, OwnMacs(adapter)), listeners);

    /// <summary>Windows는 W32Time. Linux에서는 어떤 서비스도 멈추지 않는다.</summary>
    public static ITimeService CreateTimeService() => OperatingSystem.IsWindows()
        ? new WindowsTimeService(new WindowsServiceApi("w32time"), Task.Delay)
        : new NoTimeService();

    private static NtpTransport CreateTimeTransport(AdapterInfo adapter, IPAddress serverAddress)
        => new(new NtpTransportOptions(serverAddress, TimePort, adapter.Index,
            OperatingSystem.IsLinux() ? adapter.Id : null));

    private static TftpListener CreateTftpListener(AdapterInfo adapter, IPAddress serverAddress)
        => new(new NtpTransportOptions(serverAddress, TftpPort, adapter.Index,
            OperatingSystem.IsLinux() ? adapter.Id : null));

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
