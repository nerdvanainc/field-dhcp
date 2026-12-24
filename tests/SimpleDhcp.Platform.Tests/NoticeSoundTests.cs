namespace SimpleDhcp.Platform.Tests;

public class NoticeSoundTests
{
    [Fact]
    public async Task Play_returns_at_once_and_swallows_player_failures()
    {
        var calls = new SemaphoreSlim(0);
        var sound = new NoticeSound(_ => { calls.Release(); throw new InvalidOperationException("no player"); }, [1]);
        sound.Play();
        Assert.True(await calls.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
