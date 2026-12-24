using System.Diagnostics;

namespace SimpleDhcp.Platform.Tests;

public class ArpProbeTests
{
    private static readonly MacAddress Found = new(0x020000000055);

    [Fact]
    public async Task 응답이_있으면_MAC을_돌려준다()
    {
        using var probe = new WindowsArpProbe(_ => Found, 4, TimeSpan.FromSeconds(2));
        Assert.Equal(Found, await probe.ProbeAsync(Sample.Server, default));
    }

    [Fact]
    public async Task 막혀도_제한_시간_안에_돌아오고_막힌_호출은_상한을_넘지_않는다()
    {
        using var release = new ManualResetEventSlim();
        var calls = 0;
        using var probe = new WindowsArpProbe(_ =>
        {
            Interlocked.Increment(ref calls);
            release.Wait();
            return null;
        }, 2, TimeSpan.FromMilliseconds(100));

        var watch = Stopwatch.StartNew();
        for (var i = 1; i <= 5; i++) Assert.Null(await probe.ProbeAsync(IPAddress.Parse($"192.0.2.{i}"), default));
        Assert.Null(await probe.ProbeAsync(IPAddress.Parse("192.0.2.1"), default));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
        Assert.Equal(2, Volatile.Read(ref calls));
        release.Set();
    }

    [Fact]
    public async Task 취소는_바로_돌아온다()
    {
        using var release = new ManualResetEventSlim();
        using var probe = new WindowsArpProbe(_ => { release.Wait(); return null; }, 2, TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.ProbeAsync(Sample.Server, cancel.Token));
        release.Set();
    }

    [Fact]
    public async Task 조회_오류는_응답_없음이다()
    {
        using var probe = new WindowsArpProbe(_ => throw new InvalidOperationException(), 2, TimeSpan.FromSeconds(2));
        Assert.Null(await probe.ProbeAsync(Sample.Server, default));
    }

    [Fact]
    public async Task 이웃_표에서_같은_장치의_항목만_읽는다()
    {
        const string header = "IP address       HW type     Flags       HW address            Mask     Device\n";
        var table = header + "192.168.100.1    0x1         0x2         02:00:00:00:00:11     *        docker0\n";
        var sent = 0;
        using var probe = new LinuxArpProbe(() => table, _ =>
        {
            sent++;
            table += "192.168.100.1    0x1         0x0         00:00:00:00:00:00     *        eth0\n"
                + "192.168.100.1    0x1         0x2         02:00:00:00:00:55     *        eth0\n";
        }, "eth0", TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(20));
        Assert.Equal(Found, await probe.ProbeAsync(Sample.Server, default));
        Assert.Equal(1, sent);
        Assert.Null(await probe.ProbeAsync(IPAddress.Parse("192.0.2.77"), default));
    }
}
