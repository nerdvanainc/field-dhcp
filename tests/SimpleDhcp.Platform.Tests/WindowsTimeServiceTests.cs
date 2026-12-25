namespace SimpleDhcp.Platform.Tests;

/// <summary>실제 서비스는 멈추거나 시작하지 않는다. 상태 읽기 하나만 실제 OS에 한다.</summary>
public class WindowsTimeServiceTests
{
    /// <summary>States를 차례로 돌려주고 마지막 값을 유지한다. 요청을 받으면 다음 상태 목록으로 바꾼다.</summary>
    private sealed class FakeScm(params ServiceState[] states) : IServiceApi
    {
        private Queue<ServiceState> _states = new(states);
        public ServiceState[] AfterStop = [ServiceState.StopPending, ServiceState.Stopped];
        public ServiceState[] AfterStart = [ServiceState.StartPending, ServiceState.Running];
        public int Stops, Starts, Queries;
        public Exception? StopError, StartError;

        public ServiceState Query()
        {
            Queries++;
            return _states.Count > 1 ? _states.Dequeue() : _states.Peek();
        }

        public void RequestStop()
        {
            Stops++;
            if (StopError is not null) throw StopError;
            _states = new(AfterStop);
        }

        public void RequestStart()
        {
            Starts++;
            if (StartError is not null) throw StartError;
            _states = new(AfterStart);
        }
    }

    private static WindowsTimeService Service(FakeScm scm) => new(scm, (_, _) => Task.CompletedTask);

    [Theory]
    [InlineData(nameof(ServiceState.Stopped), false)]
    [InlineData(nameof(ServiceState.Missing), false)]
    [InlineData(nameof(ServiceState.Running), true)]
    [InlineData(nameof(ServiceState.StartPending), true)]
    [InlineData(nameof(ServiceState.Paused), true)]
    public async Task 동작_중인지_본다(string state, bool active)
        => Assert.Equal(active, await Service(new FakeScm(Enum.Parse<ServiceState>(state))).IsActiveAsync(default));

    [Fact]
    public async Task 멈추는_중이면_기다린_뒤_원래_꺼진_것으로_본다()
    {
        var scm = new FakeScm(ServiceState.StopPending, ServiceState.StopPending, ServiceState.Stopped);
        Assert.False(await Service(scm).IsActiveAsync(default));
        Assert.Equal(0, scm.Stops);
    }

    [Fact]
    public async Task 멈추기가_끝나지_않으면_시간_제한으로_끝난다()
    {
        var scm = new FakeScm(ServiceState.StopPending);
        await Assert.ThrowsAsync<TimeoutException>(() => Service(scm).IsActiveAsync(default));
        Assert.InRange(scm.Queries, 2, 1000);
    }

    [Fact]
    public async Task 멈추고_멈출_때까지_기다린다()
    {
        var scm = new FakeScm(ServiceState.Running);
        await Service(scm).StopAsync(default);
        Assert.Equal(1, scm.Stops);
        Assert.Equal(ServiceState.Stopped, scm.Query());
    }

    [Fact]
    public async Task 시작_중이면_끝나기를_기다렸다가_멈춘다()
    {
        var scm = new FakeScm(ServiceState.StartPending, ServiceState.StartPending, ServiceState.Running);
        await Service(scm).StopAsync(default);
        Assert.Equal(1, scm.Stops);
    }

    [Fact]
    public async Task 멈춰_있으면_멈춤을_요청하지_않는다()
    {
        var scm = new FakeScm(ServiceState.Stopped);
        await Service(scm).StopAsync(default);
        Assert.Equal(0, scm.Stops);
    }

    [Fact]
    public async Task 멈추지_않으면_시간_제한으로_끝난다()
    {
        var scm = new FakeScm(ServiceState.Running) { AfterStop = [ServiceState.StopPending] };
        await Assert.ThrowsAsync<TimeoutException>(() => Service(scm).StopAsync(default));
        Assert.Equal(1, scm.Stops);
    }

    [Fact]
    public async Task 시작하고_동작할_때까지_기다린다()
    {
        var scm = new FakeScm(ServiceState.Stopped);
        await Service(scm).StartAsync(default);
        Assert.Equal(1, scm.Starts);
        Assert.Equal(ServiceState.Running, scm.Query());
    }

    [Fact]
    public async Task 멈추는_중이면_멈춘_뒤에_시작한다()
    {
        var scm = new FakeScm(ServiceState.StopPending, ServiceState.StopPending, ServiceState.Stopped);
        await Service(scm).StartAsync(default);
        Assert.Equal(1, scm.Starts);
    }

    [Theory]
    [InlineData(nameof(ServiceState.Running))]
    [InlineData(nameof(ServiceState.StartPending))]
    public async Task 이미_켜져_있으면_시작을_요청하지_않는다(string state)
    {
        var scm = new FakeScm(Enum.Parse<ServiceState>(state), ServiceState.Running);
        await Service(scm).StartAsync(default);
        Assert.Equal(0, scm.Starts);
    }

    [Fact]
    public async Task 시작하다_다시_멈추면_실패다()
    {
        var scm = new FakeScm(ServiceState.Stopped) { AfterStart = [ServiceState.StartPending, ServiceState.Stopped] };
        await Assert.ThrowsAsync<TimeoutException>(() => Service(scm).StartAsync(default));
    }

    [Fact]
    public async Task 요청이_거절되면_그대로_알린다()
    {
        var stop = new FakeScm(ServiceState.Running) { StopError = new IOException("denied") };
        await Assert.ThrowsAsync<IOException>(() => Service(stop).StopAsync(default));
        var start = new FakeScm(ServiceState.Stopped) { StartError = new IOException("disabled") };
        await Assert.ThrowsAsync<IOException>(() => Service(start).StartAsync(default));
    }

    [Fact]
    public async Task 서비스가_없으면_시작은_실패다()
        => await Assert.ThrowsAnyAsync<IOException>(() => Service(new FakeScm(ServiceState.Missing)).StartAsync(default));

    [Fact]
    public async Task Linux용은_아무_서비스도_멈추지_않는다()
    {
        var service = new NoTimeService();
        Assert.False(await service.IsActiveAsync(default));
        await service.StartAsync(default);
    }

    [Fact]
    public void 실제_SCM에서_상태를_읽는다()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(Enum.IsDefined(new WindowsServiceApi("w32time").Query()));
        Assert.Equal(ServiceState.Missing, new WindowsServiceApi("SimpleDhcp-no-such-service").Query());
    }
}
