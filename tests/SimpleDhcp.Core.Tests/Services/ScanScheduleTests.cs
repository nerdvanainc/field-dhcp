using System.Net;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using SimpleDhcp.Core.Services;

namespace SimpleDhcp.Core.Tests.Services;

public class ScanScheduleTests
{
    private static readonly MacAddress M1 = new(0x020000000001), M2 = new(0x020000000002);
    private static readonly IPAddress A1 = IPAddress.Parse("192.0.2.1"), A2 = IPAddress.Parse("192.0.2.2");
    private readonly FakeTimeProvider time = new();
    private readonly List<(MacAddress Mac, IPAddress Address, double At, CancellationToken Token)> calls = [];
    private readonly DateTimeOffset start;

    public ScanScheduleTests() => start = time.GetUtcNow();

    private ScanSchedule Immediate() => new(time, (mac, address, token) =>
    {
        calls.Add((mac, address, (time.GetUtcNow() - start).TotalSeconds, token));
        return Task.CompletedTask;
    });

    private void Run(int seconds)
    {
        for (var i = 0; i < seconds; i++) time.Advance(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void 부여_뒤_2_10_30_90초에_부른다()
    {
        using var schedule = Immediate();
        schedule.Start(M1, A1);
        Run(200);
        Assert.Equal([2, 10, 30, 90], calls.Select(c => c.At));
        Assert.All(calls, c => Assert.Equal((M1, A1), (c.Mac, c.Address)));
    }

    [Fact]
    public void 다시_부여되면_처음부터_시작한다()
    {
        using var schedule = Immediate();
        schedule.Start(M1, A1);
        Run(5);
        schedule.Start(M1, A1);
        Run(200);
        Assert.Equal([2, 7, 15, 35, 95], calls.Select(c => c.At));
        Assert.True(calls[0].Token.IsCancellationRequested);
        Assert.False(calls[1].Token.IsCancellationRequested);
    }

    [Fact]
    public void 같은_장비가_다른_IP를_받으면_이전_IP는_그만둔다()
    {
        using var schedule = Immediate();
        schedule.Start(M1, A1);
        Run(5);
        schedule.Start(M1, A2);
        Run(200);
        Assert.Equal([A1, A2, A2, A2, A2], calls.Select(c => c.Address));
    }

    [Fact]
    public void 장비_하나만_취소한다()
    {
        using var schedule = Immediate();
        schedule.Start(M1, A1);
        schedule.Start(M2, A2);
        Run(5);
        schedule.Cancel(M1);
        schedule.Cancel(new MacAddress(0x020000000009));
        Run(200);
        Assert.Single(calls, c => c.Mac == M1);
        Assert.Equal(4, calls.Count(c => c.Mac == M2));
        Assert.True(calls.First(c => c.Mac == M1).Token.IsCancellationRequested);
    }

    [Fact]
    public void Dispose하면_모두_멈춘다()
    {
        var schedule = Immediate();
        schedule.Start(M1, A1);
        schedule.Start(M2, A2);
        Run(5);
        schedule.Dispose();
        schedule.Dispose();
        schedule.Start(M1, A1);
        Run(200);
        Assert.Equal(2, calls.Count);
        Assert.All(calls, c => Assert.True(c.Token.IsCancellationRequested));
    }

    /// <summary>끝내라고 할 때까지 끝나지 않는 콜백.</summary>
    private sealed class Blocking
    {
        private readonly Channel<(IPAddress Address, TaskCompletionSource Done)> started =
            Channel.CreateUnbounded<(IPAddress, TaskCompletionSource)>();
        private int running;
        public int Count;
        public int Peak;

        public async Task Callback(MacAddress mac, IPAddress address, CancellationToken token)
        {
            Interlocked.Increment(ref Count);
            Peak = Math.Max(Peak, Interlocked.Increment(ref running));
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            started.Writer.TryWrite((address, done));
            await done.Task;
            Interlocked.Decrement(ref running);
        }

        public async Task<(IPAddress Address, TaskCompletionSource Done)> NextAsync()
            => await started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task 앞선_콜백이_끝나지_않으면_겹치지_않고_끝난_뒤_한_번_부른다()
    {
        var blocking = new Blocking();
        using var schedule = new ScanSchedule(time, blocking.Callback);
        schedule.Start(M1, A1);
        Run(2);
        var first = await blocking.NextAsync();
        Run(40);
        Assert.Equal(1, blocking.Count);

        // 10초와 30초를 놓쳤으므로 한 번만 뒤이어 부른다
        first.Done.SetResult();
        var second = await blocking.NextAsync();
        Assert.Equal(2, blocking.Count);
        second.Done.SetResult();
        await Task.Delay(50);
        Assert.Equal(2, blocking.Count);

        Run(60);
        (await blocking.NextAsync()).Done.SetResult();
        Assert.Equal(3, blocking.Count);
        Assert.Equal(1, blocking.Peak);
    }

    [Fact]
    public async Task 다시_부여되어도_이전_콜백과_겹치지_않는다()
    {
        var blocking = new Blocking();
        using var schedule = new ScanSchedule(time, blocking.Callback);
        schedule.Start(M1, A1);
        Run(2);
        var first = await blocking.NextAsync();
        schedule.Start(M1, A2);
        Run(5);
        Assert.Equal(1, blocking.Count);
        first.Done.SetResult();
        var second = await blocking.NextAsync();
        Assert.Equal(A2, second.Address);
        second.Done.SetResult();
        Assert.Equal(1, blocking.Peak);
    }

    [Fact]
    public async Task 콜백의_예외가_다음_실행을_막지_않는다()
    {
        var count = 0;
        using var schedule = new ScanSchedule(time, (_, _, _) =>
        {
            count++;
            return count % 2 == 0 ? Task.FromException(new InvalidOperationException()) : throw new InvalidOperationException();
        });
        schedule.Start(M1, A1);
        Run(100);
        await Task.Yield();
        Assert.Equal(4, count);
    }
}
