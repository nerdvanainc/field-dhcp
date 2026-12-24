using Microsoft.Extensions.Time.Testing;
using SimpleDhcp.App.ViewModels;

namespace SimpleDhcp.App.Tests;

public class ExitFlowTests
{
    private sealed class Flow
    {
        public readonly FakeTimeProvider Time = new();
        public bool Active;
        public CloseChoice Choice = CloseChoice.Cancel;
        public int Asked, Hidden, Finished, Shutdowns;
        public TaskCompletionSource Server = new();
        public readonly ExitFlow Exit;

        public Flow() => Exit = new ExitFlow(() => Active, () => { Asked++; return Task.FromResult(Choice); },
            () => { Shutdowns++; return Server.Task; }, Time, () => Hidden++, () => Finished++);
    }

    [Fact]
    public async Task Idle_close_exits_without_asking()
    {
        var f = new Flow();
        f.Server.SetResult();
        await f.Exit.CloseRequestedAsync();
        Assert.Equal((0, 1), (f.Asked, f.Finished));
    }

    [Theory]
    [InlineData(CloseChoice.Cancel, 0, 0)]
    [InlineData(CloseChoice.ToTray, 1, 0)]
    [InlineData(CloseChoice.StopAndExit, 0, 1)]
    public async Task Active_close_asks(CloseChoice choice, int hidden, int finished)
    {
        var f = new Flow { Active = true, Choice = choice };
        f.Server.SetResult();
        await f.Exit.CloseRequestedAsync();
        Assert.Equal((1, hidden, finished), (f.Asked, f.Hidden, f.Finished));
    }

    [Fact]
    public async Task Exit_waits_for_restore_and_shows_progress_only_once()
    {
        var f = new Flow { Active = true };
        var exit = f.Exit.ExitAsync();
        Assert.True(f.Exit.IsExiting);
        await f.Exit.ExitAsync();
        await f.Exit.CloseRequestedAsync();
        Assert.Equal((1, 0, 0), (f.Shutdowns, f.Finished, f.Asked));
        f.Server.SetResult();
        await exit;
        Assert.Equal(1, f.Finished);
    }

    [Fact]
    public async Task Exit_gives_up_after_fifteen_seconds()
    {
        var f = new Flow();
        var exit = f.Exit.ExitAsync();
        f.Time.Advance(TimeSpan.FromSeconds(14));
        Assert.False(exit.IsCompleted);
        f.Time.Advance(TimeSpan.FromSeconds(2));
        await exit.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, f.Finished);
    }

    [Fact]
    public async Task A_failing_shutdown_still_exits()
    {
        var f = new Flow();
        f.Server.SetException(new IOException("x"));
        await f.Exit.ExitAsync();
        Assert.Equal(1, f.Finished);
    }
}
