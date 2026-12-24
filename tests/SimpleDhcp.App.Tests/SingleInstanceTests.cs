using SimpleDhcp.App.Services;

namespace SimpleDhcp.App.Tests;

public sealed class SingleInstanceTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "sdhcp-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    [Fact]
    public void Second_instance_is_refused_and_can_signal_the_first()
    {
        using var first = SingleInstance.TryAcquire(dir);
        Assert.NotNull(first);
        var received = new System.Collections.Concurrent.BlockingCollection<string>();
        first.Listen(received.Add);
        Assert.Null(SingleInstance.TryAcquire(dir));

        foreach (var command in new[] { SingleInstance.Show, SingleInstance.Show, SingleInstance.Quit })
        {
            Assert.True(SingleInstance.Send(dir, command, TimeSpan.FromSeconds(3)));
            Assert.True(received.TryTake(out var got, TimeSpan.FromSeconds(3)));
            Assert.Equal(command, got);
        }
    }

    [Fact]
    public void Messages_sent_back_to_back_are_not_lost()
    {
        // Unix에서는 수신 소켓을 닫았다 다시 여는 틈에 들어온 연결이 버려질 수 있다
        using var first = SingleInstance.TryAcquire(dir)!;
        var received = new System.Collections.Concurrent.BlockingCollection<string>();
        first.Listen(received.Add);
        for (var i = 0; i < 300; i++)
        {
            Assert.True(SingleInstance.Send(dir, SingleInstance.Show, TimeSpan.FromSeconds(3)));
            Assert.True(received.TryTake(out _, TimeSpan.FromSeconds(3)), $"message {i} was lost");
        }
    }

    [Fact]
    public void Leftover_lock_file_from_a_crash_is_not_a_problem()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, SingleInstance.LockFileName), "stale");
        using var instance = SingleInstance.TryAcquire(dir);
        Assert.NotNull(instance);
    }

    [Fact]
    public void Lock_is_free_again_after_dispose()
    {
        SingleInstance.TryAcquire(dir)!.Dispose();
        using var again = SingleInstance.TryAcquire(dir);
        Assert.NotNull(again);
    }

    [Fact]
    public void Sending_without_a_listener_fails_quickly()
        => Assert.False(SingleInstance.Send(dir, SingleInstance.Show, TimeSpan.FromMilliseconds(100)));
}
