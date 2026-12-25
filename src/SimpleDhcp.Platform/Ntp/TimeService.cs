using System.Runtime.InteropServices;

namespace SimpleDhcp.Platform;

/// <summary>SCM의 서비스 상태. Missing은 그 이름의 서비스가 없는 것이고, 나머지 값은 Win32의 값과 같다.</summary>
internal enum ServiceState { Missing, Stopped, StartPending, StopPending, Running, ContinuePending, PausePending, Paused }

/// <summary>서비스 하나에 대한 SCM 호출. 시험에서는 가짜를 쓴다.</summary>
internal interface IServiceApi
{
    ServiceState Query();
    /// <summary>멈춤을 요청만 한다. 이미 멈췄거나 지금 받을 수 없으면 아무것도 하지 않는다.</summary>
    void RequestStop();
    /// <summary>시작을 요청만 한다. 이미 켜져 있으면 아무것도 하지 않는다.</summary>
    void RequestStart();
}

/// <summary>Linux에는 멈출 서비스가 없다(설계 14장).</summary>
internal sealed class NoTimeService : ITimeService
{
    public Task<bool> IsActiveAsync(CancellationToken c) => Task.FromResult(false);
    public Task StopAsync(CancellationToken c) => Task.CompletedTask;
    public Task StartAsync(CancellationToken c) => Task.CompletedTask;
}

/// <summary>
/// Windows 시간 서비스(W32Time). 시작 유형과 설정은 바꾸지 않고 멈추고 시작하기만 한다.
/// 요청 뒤 상태가 바뀔 때까지 100ms마다 보며, 10초 안에 끝나지 않으면 TimeoutException이다.
/// </summary>
internal sealed class WindowsTimeService(IServiceApi api, Func<TimeSpan, CancellationToken, Task> delay) : ITimeService
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);
    private const int Polls = 100;

    public async Task<bool> IsActiveAsync(CancellationToken c)
    {
        var state = api.Query();
        // 남이 멈추는 중이면 우리가 멈춘 것이 아니므로 끝나기를 기다려 꺼진 것으로 본다
        for (var i = 0; state == ServiceState.StopPending; i++)
        {
            if (i >= Polls) throw Timeout("stop");
            await delay(Poll, c).ConfigureAwait(false);
            state = api.Query();
        }
        return state is not (ServiceState.Stopped or ServiceState.Missing);
    }

    public async Task StopAsync(CancellationToken c)
    {
        for (var i = 0; i < Polls; i++)
        {
            var state = api.Query();
            if (state is ServiceState.Stopped or ServiceState.Missing) return;
            // 시작 중이면 끝난 뒤에야 멈춤을 받는다
            if (state is ServiceState.Running or ServiceState.Paused) api.RequestStop();
            await delay(Poll, c).ConfigureAwait(false);
        }
        throw Timeout("stop");
    }

    public async Task StartAsync(CancellationToken c)
    {
        var requested = false;
        for (var i = 0; i < Polls; i++)
        {
            var state = api.Query();
            if (state is ServiceState.Running or ServiceState.Paused) return;
            if (state == ServiceState.Missing) throw new IOException("The service does not exist");
            // 멈추는 중이면 멈춘 뒤에 시작한다
            if (state == ServiceState.Stopped && !requested)
            {
                api.RequestStart();
                requested = true;
            }
            await delay(Poll, c).ConfigureAwait(false);
        }
        throw Timeout("start");
    }

    private static TimeoutException Timeout(string what) => new($"The service did not {what} in time");
}

/// <summary>advapi32의 SCM API. 출력 문구가 없어 OS 언어와 관계없다. 호출마다 필요한 권한만으로 연다.</summary>
internal sealed partial class WindowsServiceApi(string name) : IServiceApi
{
    private const uint Connect = 0x0001, QueryStatus = 0x0004, Start = 0x0010, Stop = 0x0020, ControlStop = 1;
    private const int AlreadyRunning = 1056, DoesNotExist = 1060, CannotAcceptControl = 1061, NotActive = 1062;

    public ServiceState Query()
    {
        var state = ServiceState.Missing;
        With(QueryStatus, service =>
        {
            if (!QueryServiceStatus(service, out var status)) throw Failure("query");
            state = (ServiceState)status.CurrentState;
        }, mayBeMissing: true);
        return state;
    }

    public void RequestStop() => With(Stop, service =>
    {
        if (!ControlService(service, ControlStop, out _) && Marshal.GetLastPInvokeError() is not (NotActive or CannotAcceptControl))
            throw Failure("stop");
    });

    public void RequestStart() => With(Start, service =>
    {
        if (!StartService(service, 0, 0) && Marshal.GetLastPInvokeError() != AlreadyRunning) throw Failure("start");
    });

    private void With(uint access, Action<nint> use, bool mayBeMissing = false)
    {
        var manager = OpenSCManager(null, null, Connect);
        if (manager == 0) throw Failure("open the service manager");
        try
        {
            var service = OpenService(manager, name, access);
            if (service == 0)
            {
                if (mayBeMissing && Marshal.GetLastPInvokeError() == DoesNotExist) return;
                throw Failure("open the service");
            }
            try { use(service); }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    private static IOException Failure(string what) => new($"Cannot {what}: error {Marshal.GetLastPInvokeError()}");

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint OpenSCManager(string? machine, string? database, uint access);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint OpenService(nint manager, string name, uint access);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceStatus(nint service, out ServiceStatus status);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ControlService(nint service, uint control, out ServiceStatus status);

    [LibraryImport("advapi32.dll", EntryPoint = "StartServiceW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartService(nint service, uint count, nint args);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(nint handle);
}
