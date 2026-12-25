using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform.Tests;

/// <summary>같은 프로세스에서 실제 파이프(소켓)로 화면 쪽과 권한 쪽을 잇는다. 서버는 가짜 의존을 쓴다.</summary>
public sealed class RemoteControlTests : IAsyncLifetime
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly IPAddress Offered = IPAddress.Parse("192.168.100.100");

    private sealed class FakeProcess(Task<int> exit, int? id = null) : IHelperProcess
    {
        public int Id => id ?? Environment.ProcessId;
        public Task<int> WaitForExitAsync(CancellationToken cancel) => exit.WaitAsync(cancel);
        public bool IsCancelledExit(int code) => code is 126 or 127;
        public void Dispose() { }
    }

    private readonly Rig _rig = new();
    private readonly CancellationTokenSource _helperShutdown = new();
    private readonly List<Task<int>> _helpers = [];
    private Func<IReadOnlyList<string>, IHelperProcess> _start;
    private bool _restorePending;
    private TimeSpan _timeout = TimeSpan.FromSeconds(10), _stopTimeout = TimeSpan.FromSeconds(15);
    private IServerControl? _control;

    public RemoteControlTests() => _start = RunHelper;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_control is not null) await _control.DisposeAsync();
        _helperShutdown.Cancel();
        await Task.WhenAll(_helpers).WaitAsync(TimeSpan.FromSeconds(10));
        _helperShutdown.Dispose();
    }

    private IHelperProcess RunHelper(IReadOnlyList<string> args)
    {
        var helper = Task.Run(() => HelperHost.RunAsync([.. args], new HelperOptions(),
            name => name == "PKEXEC_UID" ? IpcEndpointTests.CurrentUid.ToString() : null,
            // 권한 프로세스마다 새 세션이다
            () =>
            {
                var session = new ServerManager(_rig.Dependencies());
                return session;
            }, null, _helperShutdown.Token));
        _helpers.Add(helper);
        return new FakeProcess(helper);
    }

    private IServerControl Control
    {
        get
        {
            if (_control is not null) return _control;
            var connector = new HelperConnector(() => IpcEndpoint.Listen(IpcEndpointTests.CurrentUid),
                args => _start(args), _timeout, TimeProvider.System);
            _control = new RemoteServerControl(connector.ConnectAsync, () => _restorePending || _rig.Store.Exists,
                "restore.json", TimeProvider.System, _stopTimeout);
            _rig.Watch(_control);
            return _control;
        }
    }

    [Fact]
    public async Task 시작_임대_중지_재시작이_권한_프로세스_하나로_된다()
    {
        Assert.True(await Control.StartAsync(Rig.Request()));
        Assert.Equal(SessionState.Running, Control.GetState(Sample.WinId));
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Request, Sample.Server, Offered));
        await _rig.Until(() => _rig.Leases.Count == 1);
        Assert.Equal((LeaseEventKind.Granted, Offered, Rig.Device),
            (_rig.Leases[0].Kind, _rig.Leases[0].Lease!.Address, _rig.Leases[0].Lease!.Mac));

        Assert.True(await Control.SetReservationsAsync(new Dictionary<MacAddress, IPAddress>()));
        Assert.False(await Control.SetReservationsAsync(new Dictionary<MacAddress, IPAddress> { [Rig.Device] = Sample.Server }));
        Assert.Equal(ErrorCodes.ConfigInvalid, Assert.Single(_rig.Errors));

        await Control.StopAsync();
        Assert.Equal(SessionState.Stopped, Control.GetState(Sample.WinId));
        Assert.Null(_rig.Store.Saved);
        Assert.True(await Control.StartAsync(Rig.Request()));
        Assert.True(await Control.RestoreAsync() is false);
        await Control.StopAsync();
        Assert.True(await Control.RestoreAsync());
        _ = Assert.Single(_helpers);
        Assert.False(_helpers[0].IsCompleted);

        await Control.DisposeAsync();
        Assert.Equal(0, await _helpers[0].WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task 요청과_OFFER_알림이_권한_프로세스에서_화면으로_전해진다()
    {
        Assert.True(await Control.StartAsync(Rig.Request()));
        _rig.Transport.Deliver(Rig.Packet(DhcpMessageType.Discover));
        await _rig.Until(() => _rig.Activity.Count == 2);
        Assert.Equal([new DhcpActivity(DhcpActivityKind.Discover, Rig.Device), new DhcpActivity(DhcpActivityKind.Offer, Rig.Device)],
            _rig.Activity);
        await Control.StopAsync();
    }

    [Fact]
    public async Task 훑기와_연결과_발견이_권한_프로세스를_거친다()
    {
        Assert.False(await Control.ConnectStaticAsync(Sample.WinId, IPAddress.Parse("10.0.0.5")));
        Assert.True(await Control.StartAsync(Rig.Request()));
        _rig.Network.Hosts["10.0.1.7"] = Arp.Fixed;

        Assert.True(await Control.FindStaticAsync(Sample.WinId, ["10.0.1.0/24"]));
        await _rig.Until(() => _rig.Found.Count == 1 && _rig.Progress.Count == 2);
        Assert.Equal((Sample.WinId, new StaticDevice(Arp.Fixed, IPAddress.Parse("10.0.1.7"))), _rig.Found[0]);
        Assert.Equal([new(1, 1, "10.0.1.0/24", false), new FindProgress(1, 1, null, true)], _rig.Progress);
        Assert.True(await Control.ConnectStaticAsync(Sample.WinId, IPAddress.Parse("10.0.1.7")));
        Assert.Single(_rig.Addresses.Temps);
        Assert.False(await Control.FindStaticAsync(Sample.WinId, ["192.0.2.0/24"]));
        Assert.False(await Control.FindStaticAsync(Sample.WinId, [.. Enumerable.Repeat("10.0.0.0/24", 33)]));
        await _rig.Until(() => _rig.Errors.Count(e => e == ErrorCodes.FindInvalid) == 2);

        await Control.StopAsync();
        Assert.Empty(_rig.Addresses.Temps);
        Assert.Empty(_rig.Store.Entries);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("token")]
    [InlineData("stop")]
    [InlineData("disconnect")]
    public async Task 훑는_중에도_취소와_중지가_바로_처리되고_임시_IP가_남지_않는다(string how)
    {
        Assert.True(await Control.StartAsync(Rig.Request()));
        _rig.Network.Hang = true;
        using var cancel = new CancellationTokenSource();
        var find = Control.FindStaticAsync(Sample.WinId, ["10.0.0.0/24"], cancel.Token);
        await _rig.Network.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(_rig.Addresses.Temps);

        switch (how)
        {
            case "cancel": await Control.CancelFindAsync(Sample.WinId).WaitAsync(TimeSpan.FromSeconds(5)); break;
            case "token": await cancel.CancelAsync(); break;
            case "stop": await Control.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)); break;
            case "disconnect": await Control.DisposeAsync(); break;
        }

        Assert.False(await find.WaitAsync(TimeSpan.FromSeconds(5)));
        await _rig.Until(() => _rig.Addresses.Temps.Count == 0);
    }

    [Fact]
    public async Task Dispose는_중지와_복원을_기다린다()
    {
        Assert.True(await Control.StartAsync(Rig.Request()));
        await Control.DisposeAsync();
        Assert.Equal(1, _rig.Steps.Count("restore"));
        Assert.Null(_rig.Store.Saved);
        Assert.DoesNotContain(NoticeCodes.RestorePending, _rig.Notices);
        Assert.False(await Control.StartAsync(Rig.Request()));
    }

    [Fact]
    public async Task 거부된_시작은_오류를_전하고_false다()
    {
        _rig.Detector.Result = new(OtherServerStatus.Found, IPAddress.Parse("192.168.100.9"), null);
        Assert.False(await Control.StartAsync(Rig.Request()));
        var error = Assert.Single(_rig.ErrorList);
        Assert.Equal((ErrorCodes.OtherServer, "192.168.100.9"), (error.Code, error.Args[0]));
        Assert.Equal(SessionState.Stopped, Control.GetState(Sample.WinId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 시작_도중의_취소와_중지(bool byToken)
    {
        _rig.Steps.HangAt = "open";
        using var cancel = new CancellationTokenSource();
        var start = Control.StartAsync(Rig.Request(), cancel.Token);
        await _rig.Steps.Hanging.Task;
        if (byToken) cancel.Cancel();
        else await Control.StopAsync();
        Assert.False(await start.WaitAsync(TimeSpan.FromSeconds(10)));
        await _rig.Until(() => Control.GetState(Sample.WinId) == SessionState.Stopped);
        Assert.Equal(1, _rig.Steps.Count("restore"));
        Assert.Empty(_rig.Errors);
    }

    [Fact]
    public async Task 종료_신호를_받으면_복원하고_끝난다()
    {
        Assert.True(await Control.StartAsync(Rig.Request()));
        _helperShutdown.Cancel();
        Assert.Equal(0, await _helpers[0].WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(_rig.Store.Saved);
        await _rig.Until(() => Control.GetState(Sample.WinId) == SessionState.Stopped);
        Assert.DoesNotContain(NoticeCodes.RestorePending, _rig.Notices);
    }

    /// <summary>접속한 뒤 시험이 시키는 대로 구는 권한 프로세스.</summary>
    private IHelperProcess Script(Func<Stream, LineChannel, Task> script, TaskCompletionSource? done = null)
    {
        _start = args =>
        {
            var helper = Task.Run(async () =>
            {
                await using var stream = await IpcEndpoint.ConnectAsync(args[2], int.Parse(args[4]), IpcEndpointTests.CurrentUid, None);
                await script(stream!, new LineChannel(stream!));
                done?.TrySetResult();
                return 0;
            });
            _helpers.Add(helper);
            return new FakeProcess(new TaskCompletionSource<int>().Task);
        };
        return null!;
    }

    [Fact]
    public async Task 권한_프로세스가_갑자기_끝나면_알리고_복원_파일이_남았는지_알린다()
    {
        Script(async (_, channel) =>
        {
            var start = (StartCommand)(await channel.ReadAsync(None))!;
            await channel.WriteAsync(new StateMessage(Sample.WinId, "Running"), None);
            await channel.WriteAsync(new ReplyMessage(start.Id, true), None);
            await Task.Delay(100);
        });
        _restorePending = true;
        Assert.True(await Control.StartAsync(Rig.Request()));
        await _rig.Until(() => _rig.Notices.Contains(NoticeCodes.RestorePending));
        Assert.Equal(SessionState.Faulted, Control.GetState(Sample.WinId));
        Assert.Equal(ErrorCodes.HelperExited, Assert.Single(_rig.Errors));
        await Control.StopAsync();
    }

    [Theory]
    [InlineData("""{"type":"stop","id":1}""")]
    [InlineData("""{"type":"state","adapterId":"a","state":"2"}""")]
    [InlineData("""{"type":"state","adapterId":"","state":"Running"}""")]
    [InlineData("""{"type":"lease","adapterId":"a","kind":"Granted","lease":{"mac":"x","address":"y","hostName":null,"grantedAt":"2026-01-01T00:00:00Z","expiresAt":"2026-01-01T00:00:00Z"},"otherServer":null}""")]
    [InlineData("garbage")]
    public async Task 권한_쪽의_잘못된_메시지는_연결을_끊는다(string line)
    {
        var closed = new TaskCompletionSource();
        Script(async (stream, channel) =>
        {
            await channel.ReadAsync(None);
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(line + "\n"));
            Assert.Null(await channel.ReadAsync(None));
        }, closed);
        Assert.False(await Control.StartAsync(Rig.Request()).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(ErrorCodes.ProtocolError, Assert.Single(_rig.Errors));
        Assert.Equal(SessionState.Stopped, Control.GetState(Sample.WinId));
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task 중지_응답이_없으면_제한_시간_뒤에_닫고_복원_여부를_알린다()
    {
        Script(async (_, channel) =>
        {
            var start = (StartCommand)(await channel.ReadAsync(None))!;
            await channel.WriteAsync(new StateMessage(Sample.WinId, "Running"), None);
            await channel.WriteAsync(new ReplyMessage(start.Id, true), None);
            while (await channel.ReadAsync(None) is not null) { }
        });
        _stopTimeout = TimeSpan.FromMilliseconds(200);
        _restorePending = true;
        Assert.True(await Control.StartAsync(Rig.Request()));
        await Control.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(NoticeCodes.RestorePending, _rig.Notices[^1]);
    }

    public static TheoryData<string> Launches() => new() { "uac-cancel", "pkexec-126", "pkexec-127", "exit-1", "missing", "failed", "timeout", "rejected" };

    [Theory]
    [MemberData(nameof(Launches))]
    public async Task 권한_프로세스를_띄우지_못하면_구분해서_알린다(string how)
    {
        var never = new TaskCompletionSource<int>().Task;
        if (how == "timeout") _timeout = TimeSpan.FromMilliseconds(200);
        _start = args =>
        {
            switch (how)
            {
                case "uac-cancel": throw new ElevationException(null);
                case "missing": throw new ElevationException(ErrorCodes.PkexecMissing);
                case "failed": throw new IOException("boom");
                case "pkexec-126": return new FakeProcess(Task.FromResult(126));
                case "pkexec-127": return new FakeProcess(Task.FromResult(127));
                case "exit-1": return new FakeProcess(Task.FromResult(1));
                case "rejected":
                    // 다른 프로세스가 먼저 접속한 상황
                    var intruder = IpcEndpoint.ConnectAsync(args[2], Environment.ProcessId, IpcEndpointTests.CurrentUid, None);
                    _helpers.Add(intruder.ContinueWith(t => { t.Result?.Dispose(); return 0; }));
                    if (!OperatingSystem.IsWindows()) return new FakeProcess(never);
                    return new FakeProcess(never, Environment.ProcessId + 1);
                default: return new FakeProcess(never);
            }
        };
        // Linux의 상대 확인은 uid다
        if (how == "rejected" && !OperatingSystem.IsWindows())
        {
            var connector = new HelperConnector(() => IpcEndpoint.Listen(IpcEndpointTests.CurrentUid + 1), a => _start(a), _timeout, TimeProvider.System);
            _control = new RemoteServerControl(connector.ConnectAsync, () => false, "restore.json", TimeProvider.System, _stopTimeout);
            _rig.Watch(_control);
        }

        Assert.False(await Control.StartAsync(Rig.Request()).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(SessionState.Stopped, Control.GetState(Sample.WinId));
        if (how is "uac-cancel" or "pkexec-126" or "pkexec-127")
        {
            Assert.Empty(_rig.Errors);
            Assert.Equal(NoticeCodes.ElevationCancelled, Assert.Single(_rig.Notices));
        }
        else
        {
            var expected = how switch
            {
                "exit-1" => ErrorCodes.HelperExited, "missing" => ErrorCodes.PkexecMissing,
                "failed" => ErrorCodes.HelperLaunchFailed, "timeout" => ErrorCodes.HelperTimeout,
                _ => ErrorCodes.HelperPeerRejected,
            };
            Assert.Equal(expected, Assert.Single(_rig.Errors));
        }
    }

    [Fact]
    public async Task 종료를_지켜볼_수_없어도_접속을_기다린다()
    {
        _start = args =>
        {
            _ = Task.Delay(100)
                .ContinueWith(_ => { RunHelper(args); });
            return new FakeProcess(Task.FromException<int>(new System.ComponentModel.Win32Exception(5)));
        };
        Assert.True(await Control.StartAsync(Rig.Request()));
    }

    [Fact]
    public async Task 연결을_기다리는_중에_중지하면_그만둔다()
    {
        var launched = new TaskCompletionSource();
        _start = _ => { launched.SetResult(); return new FakeProcess(new TaskCompletionSource<int>().Task); };
        var start = Control.StartAsync(Rig.Request());
        await launched.Task;
        await Control.StopAsync();
        Assert.False(await start.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(SessionState.Stopped, Control.GetState(Sample.WinId));
        Assert.Empty(_rig.Errors);
    }

    [Theory]
    [InlineData("""{"type":"reply","replyTo":1,"ok":true}""")]
    [InlineData("""{"type":"run","id":1,"command":"x"}""")]
    public async Task 화면이_잘못_보내면_권한_쪽은_복원하고_끝난다(string line)
    {
        using var listener = IpcEndpoint.Listen(IpcEndpointTests.CurrentUid);
        var helper = RunHelper(["--helper", "--pipe", listener.Address, "--parent", Environment.ProcessId.ToString()]);
        await using var stream = await listener.AcceptAsync(Environment.ProcessId, None);
        var channel = new LineChannel(stream!);
        await channel.WriteAsync(IpcConvert.ToCommand(1, Rig.Request()), None);
        while (await channel.ReadAsync(None) is not ReplyMessage { ReplyTo: 1 }) { }
        await stream!.WriteAsync(System.Text.Encoding.UTF8.GetBytes(line + "\n"));
        Assert.Equal(0, await helper.WaitForExitAsync(None).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, _rig.Steps.Count("restore"));
        Assert.Null(_rig.Store.Saved);
    }

    [Fact]
    public async Task 화면이_사라지면_권한_쪽은_복원하고_끝난다()
    {
        using var listener = IpcEndpoint.Listen(IpcEndpointTests.CurrentUid);
        var helper = RunHelper(["--helper", "--pipe", listener.Address, "--parent", Environment.ProcessId.ToString()]);
        var stream = await listener.AcceptAsync(Environment.ProcessId, None);
        var channel = new LineChannel(stream!);
        await channel.WriteAsync(IpcConvert.ToCommand(1, Rig.Request()), None);
        while (await channel.ReadAsync(None) is not ReplyMessage { ReplyTo: 1 }) { }
        await stream!.DisposeAsync();
        Assert.Equal(0, await helper.WaitForExitAsync(None).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, _rig.Steps.Count("restore"));
        Assert.Null(_rig.Store.Saved);
    }

    [Fact]
    public async Task 권한_쪽은_부모가_아닌_상대의_명령을_처리하지_않는다()
    {
        using var listener = IpcEndpoint.Listen(IpcEndpointTests.CurrentUid);
        var created = false;
        var code = await HelperHost.RunAsync(
            ["--helper", "--pipe", listener.Address, "--parent", (Environment.ProcessId + 1).ToString()], new HelperOptions(),
            _ => (IpcEndpointTests.CurrentUid + 1).ToString(),
            () => { created = true; return new ServerManager(_rig.Dependencies()); }, null, None);
        Assert.Equal(3, code);
        Assert.False(created);
    }
}
