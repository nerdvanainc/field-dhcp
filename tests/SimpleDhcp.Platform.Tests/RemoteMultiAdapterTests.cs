using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform.Tests;

/// <summary>실제 파이프로 이은 화면 쪽과 권한 쪽에서 어댑터 여러 개를 다룬다.</summary>
public sealed class RemoteMultiAdapterTests : IAsyncLifetime
{
    private const string A = Sample.WinId, B = "{22222222-2222-3333-4444-555555555555}";

    private sealed class FakeProcess(Task<int> exit) : IHelperProcess
    {
        public int Id => Environment.ProcessId;
        public Task<int> WaitForExitAsync(CancellationToken cancel) => exit.WaitAsync(cancel);
        public bool IsCancelledExit(int code) => code is 126 or 127;
        public void Dispose() { }
    }

    private readonly Rig _rig = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly List<Task<int>> _helpers = [];
    private Func<IReadOnlyList<string>, IHelperProcess> _start;
    private int _launches;
    private RemoteServerControl? _control;

    public RemoteMultiAdapterTests()
    {
        _start = RunHelper;
        _rig.Adapters.Set(Sample.Adapter(A) with { Name = "LAN A" },
            Sample.Adapter(B, index: 8) with { Name = "LAN B", Mac = new MacAddress(0x020000000002) });
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_control is not null) await _control.DisposeAsync();
        _shutdown.Cancel();
        await Task.WhenAll(_helpers).WaitAsync(TimeSpan.FromSeconds(10));
        _shutdown.Dispose();
    }

    private IHelperProcess RunHelper(IReadOnlyList<string> args)
    {
        var helper = Task.Run(() => HelperHost.RunAsync([.. args], new HelperOptions(),
            name => name == "PKEXEC_UID" ? IpcEndpointTests.CurrentUid.ToString() : null,
            () => new ServerManager(_rig.Dependencies()), null, _shutdown.Token));
        _helpers.Add(helper);
        return new FakeProcess(helper);
    }

    private RemoteServerControl Control
    {
        get
        {
            if (_control is not null) return _control;
            var connector = new HelperConnector(() => IpcEndpoint.Listen(IpcEndpointTests.CurrentUid),
                args => { Interlocked.Increment(ref _launches); return _start(args); }, TimeSpan.FromSeconds(10), TimeProvider.System);
            _control = new RemoteServerControl(connector.ConnectAsync, () => _rig.Store.Exists, "restore.json",
                TimeProvider.System, TimeSpan.FromSeconds(15));
            _rig.Watch(_control);
            return _control;
        }
    }

    private static SessionRequest RequestA() => Rig.Request() with { AdapterId = A };
    private static SessionRequest RequestB() => Rig.Request(server: "192.168.101.1") with { AdapterId = B };

    [Fact]
    public async Task TFTP_요청이_권한_쪽에서_화면까지_그대로_온다()
    {
        var request = RequestA();
        Assert.True(await Control.StartAsync(request with { Config = request.Config with { Tftp = true } }));
        var data = new SimpleDhcp.Core.Tftp.TftpRequest(false, "boot/펌웨어.bin", SimpleDhcp.Core.Tftp.TftpMode.Octet, new(1428)).ToBytes();
        var from = new IPEndPoint(IPAddress.Parse("192.168.100.100"), 40000);
        await _rig.Until(() => _rig.Tftp.ContainsKey(A));
        _rig.Tftp[A].Deliver(data, from);
        await _rig.Until(() => _rig.TftpRequests.Count == 1);
        var got = _rig.TftpRequests[0];
        Assert.Equal((A, from), (got.Id, got.Request.From));
        Assert.Equal(data, got.Request.Data);
    }

    [Fact]
    public async Task 두_어댑터를_권한_요청_한_번으로_켜고_하나씩_끈다()
    {
        var first = Control.StartAsync(RequestA());
        var second = Control.StartAsync(RequestB());
        Assert.True(await first);
        Assert.True(await second);
        Assert.Equal(1, _launches);
        await _rig.Until(() => Control.GetState(A) == SessionState.Running && Control.GetState(B) == SessionState.Running);
        Assert.Equal(2, Control.States.Count);

        _rig.Latest[B].Deliver(Rig.Packet(DhcpMessageType.Discover));
        await _rig.Until(() => _rig.Of<DhcpActivity>(B).Length == 2);
        Assert.Empty(_rig.Of<DhcpActivity>(A));

        await Control.StopAsync(A);
        Assert.Equal((SessionState.Stopped, SessionState.Running), (Control.GetState(A), Control.GetState(B)));
        Assert.Equal([B], _rig.Store.Entries.Select(e => e.AdapterId));
        await Control.StopAsync();
        Assert.Empty(Control.States);
        Assert.Empty(_rig.Store.Entries);
    }

    [Fact]
    public async Task 시간_서버_설정과_시각을_받아_간_장비가_파이프를_건넌다()
    {
        var request = RequestA() with { Config = RequestA().Config with { TimeServer = true } };
        Assert.True(await Control.StartAsync(request));
        var data = new byte[48];
        data[0] = 4 << 3 | 3;
        _rig.Ntp[A].Deliver(data, new IPEndPoint(IPAddress.Parse("192.168.100.100"), 123));
        await _rig.Until(() => _rig.TimeServed.Count == 1);
        Assert.Equal((A, IPAddress.Parse("192.168.100.100")), _rig.TimeServed[0]);
        await Control.StopAsync();
        await _rig.Until(() => _rig.Notices.Contains(NoticeCodes.TimeServiceRestarted));
        Assert.True(_rig.TimeService.Running);
    }

    [Fact]
    public async Task 오류는_어댑터_ID와_함께_전해진다()
    {
        Assert.True(await Control.StartAsync(RequestA()));
        Assert.False(await Control.StartAsync(Rig.Request() with { AdapterId = B }));
        var error = Assert.Single(_rig.Of<SessionError>(B));
        Assert.Equal((ErrorCodes.SubnetOverlap, "LAN A"), (error.Code, error.Args[0]));
        Assert.Equal(SessionState.Running, Control.GetState(A));
    }

    [Fact]
    public async Task 연결이_끊기면_모든_어댑터를_되돌린다()
    {
        Assert.True(await Control.StartAsync(RequestA()));
        Assert.True(await Control.StartAsync(RequestB()));
        _shutdown.Cancel();
        Assert.Equal(0, await _helpers[0].WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(_rig.Store.Entries);
        Assert.Equal((1, 1), (_rig.Steps.CountFor("restore", A), _rig.Steps.CountFor("restore", B)));
        await _rig.Until(() => Control.States.Count == 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 권한_프로세스가_죽은_뒤_새_프로세스가_되돌리면_문제_상태가_풀린다(bool byStart)
    {
        // 첫 프로세스는 두 어댑터가 동작한다고 알리고 끝난다. 복원 항목이 남는다
        _start = args =>
        {
            var helper = Task.Run(async () =>
            {
                await using var stream = await IpcEndpoint.ConnectAsync(args[2], int.Parse(args[4]), IpcEndpointTests.CurrentUid,
                    CancellationToken.None);
                var channel = new LineChannel(stream!);
                var start = (StartCommand)(await channel.ReadAsync(CancellationToken.None))!;
                await channel.WriteAsync(new StateMessage(A, "Running"), CancellationToken.None);
                await channel.WriteAsync(new StateMessage(B, "Running"), CancellationToken.None);
                await channel.WriteAsync(new ReplyMessage(start.Id, true), CancellationToken.None);
                await Task.Delay(100);
                return 0;
            });
            _helpers.Add(helper);
            return new FakeProcess(new TaskCompletionSource<int>().Task);
        };
        _rig.Store.Seed(Sample.Saved(AddressMethod.WindowsTemporary, A, null, "192.168.100.1"),
            Sample.Saved(AddressMethod.WindowsTemporary, B, null, "192.168.101.1"));
        Assert.True(await Control.StartAsync(RequestA()));
        await _rig.Until(() => Control.GetState(B) == SessionState.Faulted && Control.GetState(A) == SessionState.Faulted);

        _start = RunHelper;
        if (byStart) Assert.True(await Control.StartAsync(RequestA()));
        else Assert.True(await Control.RestoreAsync());
        var expected = byStart ? SessionState.Running : SessionState.Stopped;
        await _rig.Until(() => Control.GetState(A) == expected && Control.GetState(B) == SessionState.Stopped);
    }

    [Fact]
    public async Task 권한_요청을_거절하면_기다리던_시작도_다시_묻지_않는다()
    {
        var answer = new TaskCompletionSource<int>();
        _start = _ => new FakeProcess(answer.Task);
        var first = Control.StartAsync(RequestA());
        var second = Control.StartAsync(RequestB());
        await _rig.Until(() => _launches == 1);
        Assert.Equal((SessionState.Checking, SessionState.Checking), (Control.GetState(A), Control.GetState(B)));
        answer.SetResult(126);
        Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(await second.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, _launches);
        Assert.Equal(NoticeCodes.ElevationCancelled, Assert.Single(_rig.Notices));
        Assert.Empty(Control.States);

        // 그 뒤에 새로 누르면 다시 묻는다
        _start = RunHelper;
        Assert.True(await Control.StartAsync(RequestA()));
        Assert.Equal(2, _launches);
    }

    [Fact]
    public async Task 연결을_기다리는_중에_하나만_중지하면_나머지는_이어진다()
    {
        var release = new TaskCompletionSource();
        _start = args =>
        {
            release.Task.ContinueWith(_ => { RunHelper(args); }, TaskScheduler.Default);
            return new FakeProcess(new TaskCompletionSource<int>().Task);
        };
        var first = Control.StartAsync(RequestA());
        var second = Control.StartAsync(RequestB());
        await _rig.Until(() => _launches == 1);
        await Control.StopAsync(A).WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult();
        Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, _launches);
        Assert.Equal(SessionState.Stopped, Control.GetState(A));
        Assert.Equal(0, _rig.Steps.CountFor("apply", A));
    }

    [Fact]
    public async Task 연결을_기다리는_중에_전체_중지하면_모두_그만둔다()
    {
        _start = _ => new FakeProcess(new TaskCompletionSource<int>().Task);
        var first = Control.StartAsync(RequestA());
        var second = Control.StartAsync(RequestB());
        await _rig.Until(() => _launches == 1);
        await Control.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(await second.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, _launches);
        Assert.Empty(Control.States);
        Assert.Empty(_rig.Errors);
    }

    [Fact]
    public async Task 열여섯_어댑터의_시작과_중지를_한꺼번에_보내도_끊기지_않는다()
    {
        var adapters = Enumerable.Range(0, 16).Select(i => Sample.Adapter($"eth{i}", index: 20 + i)).ToArray();
        _rig.Adapters.Set(adapters);
        var starts = Enumerable.Range(0, 16)
            .Select(i => Control.StartAsync(Rig.Request(server: $"10.0.{i}.1") with { AdapterId = $"eth{i}" })).ToArray();
        var results = await Task.WhenAll(starts).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.All(results, Assert.True);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Control.StopAsync($"eth{i}"))).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Empty(_rig.Errors);
        Assert.Empty(_rig.Store.Entries);
    }
}
