using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Services;
using SimpleDhcp.Platform;

// 권한 프로세스로 띄워진 경우
if (args is ["--helper", ..]) return await HelperHost.RunAsync(args, new HelperOptions(AllowExplicitUid: true));

return await Cli.RunAsync(args);

internal static class Cli
{
    private const int Ok = 0, Failed = 1, Usage = 2;
    private static readonly TimeSpan ScanDelay = TimeSpan.FromSeconds(2);
    private static readonly Lock Output = new();

    private const string Help = """
        Usage:
          DhcpCli adapters
          DhcpCli start --adapter <id|name> --address <ip/prefix> [--allow-unverified] [--allow-connected]
                        [--time-server] [--seconds N] [--no-elevate | --sudo]
          DhcpCli restore [--no-elevate | --sudo]
          DhcpCli help

          --time-server answer NTP requests on UDP 123 (Windows: pauses the Windows Time service)
          --no-elevate  run the server in this process (the shell must already be elevated/root)
          --sudo        Linux only: start the helper with sudo instead of pkexec
        """;

    private sealed record Options(
        string? Adapter, IPAddress? Address, int Prefix, int? Seconds,
        bool AllowUnverified, bool AllowConnected, bool NoElevate, bool Sudo, bool TimeServer);

    public static async Task<int> RunAsync(string[] args)
    {
        switch (args.FirstOrDefault())
        {
            case "adapters" when args.Length == 1:
                return ListAdapters();
            case "start" when Parse(args[1..]) is { Adapter: not null, Address: not null } start:
                return await StartAsync(start);
            case "restore" when Parse(args[1..]) is { Adapter: null, Address: null, Seconds: null, TimeServer: false } restore:
                return await RestoreAsync(restore);
            case null or "help" or "--help":
                Console.WriteLine(Help);
                return Ok;
            default:
                Console.WriteLine(Help);
                return Usage;
        }
    }

    private static Options? Parse(string[] args)
    {
        var options = new Options(null, null, 0, null, false, false, false, false, false);
        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--adapter" when value is not null:
                    options = options with { Adapter = value };
                    i++;
                    break;
                case "--address" when value?.Split('/') is [var ip, var length]
                    && IPAddress.TryParse(ip, out var address) && address.AddressFamily == AddressFamily.InterNetwork
                    && address.ToString() == ip && int.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)
                    && prefix <= 32:
                    options = options with { Address = address, Prefix = prefix };
                    i++;
                    break;
                case "--seconds" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                    && seconds is > 0 and <= 86400:
                    options = options with { Seconds = seconds };
                    i++;
                    break;
                case "--time-server":
                    options = options with { TimeServer = true };
                    break;
                case "--allow-unverified":
                    options = options with { AllowUnverified = true };
                    break;
                case "--allow-connected":
                    options = options with { AllowConnected = true };
                    break;
                case "--no-elevate":
                    options = options with { NoElevate = true };
                    break;
                case "--sudo" when OperatingSystem.IsLinux():
                    options = options with { Sudo = true };
                    break;
                default:
                    return null;
            }
        }
        return options is { NoElevate: true, Sudo: true } ? null : options;
    }

    private static int ListAdapters()
    {
        using var provider = PlatformServices.CreateAdapterProvider();
        foreach (var a in provider.GetAdapters())
        {
            var address = a.Address is null ? "-" : $"{a.Address}/{a.PrefixLength}";
            Console.WriteLine(Ascii(
                $"{a.Id}  name=\"{a.Name}\" link={(a.IsUp ? "up" : "down")} {(a.IsWired ? "wired" : "wireless")}"
                + $"{(a.IsVirtual ? " virtual" : "")} mac={a.Mac} ip={address} origin={a.Origin}{(a.HasGateway ? " gateway" : "")}"
                + $" desc=\"{a.Description}\""));
        }
        return Ok;
    }

    private static IServerControl? CreateControl(Options options)
    {
        if (!options.NoElevate)
            return PlatformServices.CreateServerControl(options.Sudo ? HelperLaunchMethod.Sudo : HelperLaunchMethod.Elevate);
        if (Environment.IsPrivilegedProcess) return PlatformServices.CreateServerManager();
        Print("error --no-elevate requires an elevated (administrator/root) shell");
        return null;
    }

    private static async Task<int> RestoreAsync(Options options)
    {
        var control = CreateControl(options);
        if (control is null) return Failed;
        await using (control)
        {
            Subscribe(control);
            return await control.RestoreAsync() ? Ok : Failed;
        }
    }

    private static async Task<int> StartAsync(Options options)
    {
        AdapterInfo? adapter;
        using (var provider = PlatformServices.CreateAdapterProvider())
        {
            var adapters = provider.GetAdapters();
            adapter = adapters.FirstOrDefault(a => a.Id.Equals(options.Adapter, StringComparison.OrdinalIgnoreCase))
                ?? adapters.FirstOrDefault(a => a.Name.Equals(options.Adapter, StringComparison.OrdinalIgnoreCase));
        }
        if (adapter is null)
        {
            Print("error adapter-not-found (see: DhcpCli adapters)");
            return Failed;
        }
        var config = DhcpConfigRules.CreateDefault(options.Address!, options.Prefix) with { TimeServer = options.TimeServer };
        if (DhcpConfigRules.Validate(config) is { } invalid)
        {
            Print($"error config-invalid {invalid}");
            return Usage;
        }

        var control = CreateControl(options);
        if (control is null) return Failed;

        using var stop = new CancellationTokenSource();
        void Signal(PosixSignalContext context)
        {
            context.Cancel = true;
            stop.Cancel();
        }
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Signal);
        using var quit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, Signal);
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Signal);
        using var hang = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Signal);

        var scans = new ConcurrentBag<Task>();
        var result = Ok;
        await using (control)
        {
            Subscribe(control);
            control.LeaseChanged += (_, e) =>
            {
                if (e is { Kind: LeaseEventKind.Granted, Lease: { } lease }) scans.Add(ScanAsync(lease.Address, stop.Token));
            };
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            control.StateChanged += (id, state) =>
            {
                // 남은 복원 때문에 다른 어댑터의 상태가 올 수 있다
                if (id == adapter.Id && state is SessionState.Stopped or SessionState.Faulted) ended.TrySetResult();
            };

            var request = new SessionRequest(adapter.Id, config, [], options.AllowUnverified, options.AllowConnected);
            if (!await control.StartAsync(request, stop.Token)) return stop.IsCancellationRequested ? Ok : Failed;

            if (options.Seconds is { } seconds) stop.CancelAfter(TimeSpan.FromSeconds(seconds));
            try
            {
                // 다른 서버 발견 등으로 스스로 멈추면 그때 끝낸다
                await ended.Task.WaitAsync(stop.Token);
                result = Failed;
            }
            catch (OperationCanceledException)
            {
            }
            await control.StopAsync();
            if (control.GetState(adapter.Id) == SessionState.Faulted) result = Failed;
            await stop.CancelAsync();
            await Task.WhenAll(scans);
        }
        return result;
    }

    private static async Task ScanAsync(IPAddress address, CancellationToken cancel)
    {
        try
        {
            // 장비가 ACK를 받고 서비스를 열 시간을 준다
            await Task.Delay(ScanDelay, cancel);
            var scanner = new PortScanner(64, TimeSpan.FromMilliseconds(500));
            var found = await scanner.ScanAsync(address, KnownPorts.Default, null, null, cancel);
            if (found.Count == 0) Print($"scan {address} no open ports");
            foreach (var s in found)
                Print($"scan {address} port={s.Port} {s.Kind}{(s.Confirmed ? "" : " (guess)")} {s.Detail}".TrimEnd());
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException e)
        {
            Print($"scan {address} failed: {e.SocketErrorCode}");
        }
    }

    private static void Subscribe(IServerControl control)
    {
        control.StateChanged += (_, state) => Print($"state {state}");
        control.Notice += (_, n) => Print($"notice {n.Code} {string.Join(" | ", n.Args)}".TrimEnd());
        control.Error += (_, e) => Print($"error {e.Code} {string.Join(" | ", e.Args)}".TrimEnd());
        control.TimeServed += (_, address) => Print($"time {address}");
        control.LeaseChanged += (_, e) => Print(e.Lease is { } l
            ? $"lease {e.Kind} ip={l.Address} mac={l.Mac} host={l.HostName ?? "-"}"
            : $"lease {e.Kind} {e.OtherServer}".TrimEnd());
    }

    private static void Print(string text)
    {
        lock (Output)
            Console.WriteLine(Ascii($"{DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} {text}"));
    }

    /// <summary>장비가 보낸 문자열과 어댑터 이름에 무엇이 있어도 한 줄의 ASCII로 찍는다.</summary>
    private static string Ascii(string text)
        => new(text.Select(c => c is >= ' ' and <= '~' ? c : c is '\r' or '\n' ? ' ' : '?').ToArray());
}
