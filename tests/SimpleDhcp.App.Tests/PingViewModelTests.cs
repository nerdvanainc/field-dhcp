using System.Net;
using SimpleDhcp.App.ViewModels;
using SimpleDhcp.Core;
using Microsoft.Extensions.Time.Testing;

namespace SimpleDhcp.App.Tests;

public class PingViewModelTests
{
    private readonly FakeTimeProvider time = new();
    private readonly FakePinger pinger = new();
    private IPAddress? address = IPAddress.Parse("192.0.2.21");
    private string language = "en";

    private PingViewModel Create() => new(pinger, () => address, () => "board", () => language, time, a => a());

    private void Second() => time.Advance(TimeSpan.FromSeconds(1));

    [Fact]
    public void Sends_every_second_with_one_second_timeout_and_never_overlaps()
    {
        using var vm = Create();
        vm.Start();
        Assert.Equal(1000, Assert.Single(pinger.Calls).Timeout);
        Second();
        Second();
        Assert.Single(pinger.Calls); // 앞의 것이 안 끝났다
        pinger.Reply(3);
        Second();
        Assert.Equal(2, pinger.Calls.Count);
    }

    [Fact]
    public void Collects_statistics_and_localized_errors()
    {
        using var vm = Create();
        vm.Start();
        pinger.Reply(10);
        Second();
        pinger.Reply(null, "timeout");
        Assert.Equal("2", vm.SentText);
        Assert.Equal("1", vm.ReceivedText);
        Assert.Equal("50%", vm.LossText);
        Assert.Equal("10 ms", vm.AvgText);
        Assert.Equal(2, vm.Bars.Count);
        Assert.Contains("timed out", vm.Log[0]); // 최신이 위
        language = "ko";
        vm.ApplyLanguage();
        Assert.Contains("시간 초과", vm.Log[0]);
    }

    [Fact]
    public void Follows_the_current_address_and_logs_the_change()
    {
        using var vm = Create();
        vm.Start();
        pinger.Reply(1);
        address = IPAddress.Parse("192.0.2.77");
        Second();
        Assert.Equal(address, pinger.Calls[^1].Address);
        Assert.Contains(vm.Log, l => l.Contains("IP changed: 192.0.2.21 → 192.0.2.77"));
        Assert.Contains("192.0.2.77", vm.TitleText);
    }

    [Fact]
    public void Stop_cancels_and_ignores_the_late_result_and_start_resumes()
    {
        using var vm = Create();
        vm.Start();
        var first = pinger.Calls[0].Done;
        vm.Stop();
        Assert.True(first.Task.IsCanceled);
        Second();
        Assert.Single(pinger.Calls);
        Assert.Equal("0", vm.SentText);
        vm.Start();
        Assert.Equal(2, pinger.Calls.Count);
    }

    [Fact]
    public void Reset_clears_counts_and_drops_the_reply_in_flight()
    {
        using var vm = Create();
        vm.Start();
        pinger.Reply(5);
        Second();
        vm.Reset();
        pinger.Reply(5);
        Assert.Equal("0", vm.SentText);
        Assert.Empty(vm.Log);
        Assert.Empty(vm.Bars);
    }

    [Fact]
    public void Without_an_address_nothing_is_sent()
    {
        address = null;
        using var vm = Create();
        vm.Start();
        Second();
        Assert.Empty(pinger.Calls);
        Assert.Single(vm.Log);
    }
}

internal sealed class FakePinger : IPinger
{
    public readonly List<(IPAddress Address, int Timeout, TaskCompletionSource<PingReply> Done)> Calls = new();
    public Task<PingReply> SendAsync(IPAddress address, int timeoutMs, CancellationToken cancel)
    {
        // 동기 연속 실행이어야 시험이 결과를 바로 확인할 수 있다
        var done = new TaskCompletionSource<PingReply>();
        cancel.Register(() => done.TrySetCanceled(cancel));
        Calls.Add((address, timeoutMs, done));
        return done.Task;
    }
    public void Reply(double? ms, string? error = null) => Calls[^1].Done.SetResult(new PingReply(ms, error));
}
