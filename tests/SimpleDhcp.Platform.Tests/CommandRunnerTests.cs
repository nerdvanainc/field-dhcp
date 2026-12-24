namespace SimpleDhcp.Platform.Tests;

public class CommandRunnerTests
{
    private static string Shell => OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
    private static string Flag => OperatingSystem.IsWindows() ? "/c" : "-c";

    [Theory]
    [InlineData("netsh")]
    [InlineData("ip")]
    [InlineData("./tool")]
    public async Task 절대_경로가_아니면_실행하지_않는다(string file)
        => await Assert.ThrowsAsync<ArgumentException>(() => new CommandRunner().RunAsync(file, [], default));

    [Fact]
    public async Task 종료_코드와_출력을_돌려준다()
    {
        var result = await new CommandRunner().RunAsync(Shell, [Flag, "echo hello&& exit 3"], default);
        Assert.Equal(3, result.ExitCode);
        Assert.Contains("hello", result.Output);
    }

    [Fact]
    public async Task 제한_시간이_지나면_끝낸다()
    {
        var runner = new CommandRunner(TimeSpan.FromMilliseconds(300));
        var file = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "PING.EXE") : "/bin/sleep";
        string[] args = OperatingSystem.IsWindows() ? ["-n", "20", "127.0.0.1"] : ["20"];
        await Assert.ThrowsAsync<TimeoutException>(() => runner.RunAsync(file, args, default));
    }

    [Fact]
    public async Task 취소하면_끝낸다()
    {
        using var cancel = new CancellationTokenSource(200);
        var file = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "PING.EXE") : "/bin/sleep";
        string[] args = OperatingSystem.IsWindows() ? ["-n", "20", "127.0.0.1"] : ["20"];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new CommandRunner().RunAsync(file, args, cancel.Token));
    }
}
