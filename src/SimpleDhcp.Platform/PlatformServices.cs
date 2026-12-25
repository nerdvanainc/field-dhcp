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
            CreateTimeService(), CreateTimeTransport,
            CreateArpListeners(), CreateSweepProbe, CreateAddressCheck())
        {
            CreateTftpListener = CreateTftpListener,
            PcSubnets = new PcSubnetReader(ListPcSubnets).Read,
            PcMacs = ReadPcMacs,
        });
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
        if (OperatingSystem.IsWindows())
            return new WindowsOtherServerDetector(new OtherServerDetector(a => new UdpProbeSocket(IPAddress.Any, ClientPort,
                new IPEndPoint(IPAddress.Broadcast, ServerPort), a.Index, null), OtherServerWait),
                runner, SystemTools.Netsh, ProgramPath());
        // 패킷 소켓은 방화벽보다 앞에서 받으므로 firewalld가 켜져 있어도 "없음"을 믿을 수 있다
        if (OperatingSystem.IsLinux())
            return new OtherServerDetector(a => !OperatingSystem.IsLinux() ? throw Unsupported() : new LinuxProbeSocket(
                LinuxPacketSocket.Open(a.Id, LinuxPacketSocket.EtherIpv4), a.Mac, a.Index), OtherServerWait);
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
            return new LinuxArpProbe(() => OperatingSystem.IsLinux() ? LinuxPacketSocket.Open(adapter.Id) : throw Unsupported(), adapter.Mac, serverAddress,
                TimeSpan.FromMilliseconds(450));
        throw Unsupported();
    }

    /// <summary>ARP 듣기. Windows는 어댑터들이 수집 세션 하나를 나눠 쓴다.</summary>
    private static Func<AdapterInfo, IArpListener> CreateArpListeners()
    {
        if (OperatingSystem.IsWindows())
        {
            var hub = new PktMonHub(new PktMonApi());
            return adapter => hub.Listen(Guid.Parse(adapter.Id), adapter.Mac);
        }
        return adapter => OperatingSystem.IsLinux() ? new LinuxArpListener(adapter.Id) : throw Unsupported();
    }

    /// <summary>
    /// 훑기용. 대역 하나를 한꺼번에 묻고, Windows의 SendARP는 응답이 없으면 약 3초 걸려 더 기다린다.
    /// </summary>
    private static IArpProbe CreateSweepProbe(AdapterInfo adapter, IPAddress source)
        => OperatingSystem.IsWindows()
            ? new WindowsArpProbe(address => OperatingSystem.IsWindows() ? WindowsArpProbe.SendArp(address, source) : null,
                256, TimeSpan.FromMilliseconds(3500))
            : CreateArpProbe(adapter, source);

    /// <summary>Windows는 주소를 넣을 때 OS가 충돌을 확인한다(AddressConflictException).</summary>
    private static Func<AdapterInfo, IPAddress, CancellationToken, Task<bool>> CreateAddressCheck()
        => (adapter, address, cancel) => OperatingSystem.IsLinux()
            ? LinuxArpListener.IsAddressInUseAsync(adapter, address, cancel) : Task.FromResult(false);

    /// <summary>VPN처럼 어댑터 목록에 없는 것도 포함한다. 겹치는 대역에 임시 IP를 넣지 않기 위해서다.</summary>
    private static IEnumerable<(string, Func<IEnumerable<PcSubnet>>)> ListPcSubnets()
        => NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(nic => (nic.Id, (Func<IEnumerable<PcSubnet>>)(() => ReadSubnets(nic))));

    private static List<PcSubnet> ReadSubnets(NetworkInterface nic)
    {
        var result = new List<PcSubnet>();
        foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
        {
            if (unicast.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
            var prefix = unicast.IPv4Mask.GetAddressBytes().Sum(b => System.Numerics.BitOperations.PopCount(b));
            result.Add(new PcSubnet(nic.Id, nic.Name, unicast.Address, prefix));
        }
        return result;
    }

    private static IEnumerable<MacAddress> ReadPcMacs()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            var bytes = nic.GetPhysicalAddress().GetAddressBytes();
            if (bytes.Length == 6) yield return MacAddress.FromBytes(bytes);
        }
    }

    /// <summary>PC의 모든 랜 MAC. 다른 어댑터를 거쳐 되돌아온 자신의 요청도 거른다.</summary>
    private static HashSet<MacAddress> OwnMacs(AdapterInfo adapter) => [adapter.Mac, .. ReadPcMacs()];

    private static string ProgramPath()
        => Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine the program path");

    private static PlatformNotSupportedException Unsupported() => new("Only Windows and Linux are supported");
}
