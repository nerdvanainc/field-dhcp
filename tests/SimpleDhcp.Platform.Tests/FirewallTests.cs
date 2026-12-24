namespace SimpleDhcp.Platform.Tests;

public sealed class FirewallTests : IDisposable
{
    private const string Netsh = @"C:\Windows\System32\netsh.exe", Exe = @"C:\Program Files\SimpleDhcp\SimpleDhcp.exe";
    private readonly FakeRunner _runner = new();
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task 남은_규칙을_지우고_추가한다()
    {
        _runner.Respond = (_, args) => args[2] == "delete" ? new CommandResult(1, "", "") : null;
        var firewall = new WindowsFirewall(_runner, Netsh, Exe);
        Assert.Null(await firewall.OpenAsync(Sample.Adapter(), Sample.Server, default));
        Assert.Equal(
            [
                $"{Netsh} advfirewall firewall delete rule name=SimpleDhcp-DHCP-Server",
                $"{Netsh} advfirewall firewall add rule name=SimpleDhcp-DHCP-Server dir=in action=allow protocol=UDP localport=67 "
                    + $"localip=192.168.100.1,255.255.255.255 program={Exe} profile=any enable=yes",
            ], _runner.Calls);
    }

    [Fact]
    public async Task 추가에_실패하면_알린다()
    {
        _runner.Respond = (_, args) => args[2] == "add" ? new CommandResult(1, "denied", "") : null;
        await Assert.ThrowsAsync<CommandFailedException>(() =>
            new WindowsFirewall(_runner, Netsh, Exe).OpenAsync(Sample.Adapter(), Sample.Server, default));
    }

    [Fact]
    public async Task 닫기는_규칙이_없어도_성공한다()
    {
        _runner.Respond = (_, _) => new CommandResult(1, "", "");
        await new WindowsFirewall(_runner, Netsh, Exe).CloseAsync(default);
        Assert.Contains(_runner.Calls, c => c.Contains("delete rule name=SimpleDhcp-DHCP-Probe"));
    }

    [Fact]
    public async Task 규칙이_남았는데_지우지_못하면_알린다()
    {
        _runner.Respond = (_, args) => args[2] == "delete" ? new CommandResult(1, "", "") : new CommandResult(0, "", "");
        await Assert.ThrowsAsync<CommandFailedException>(() => new WindowsFirewall(_runner, Netsh, Exe).CloseAsync(default));
    }

    [Theory]
    [InlineData("ENABLED=yes", 3, "ufw")]
    [InlineData("ENABLED=no", 0, "firewall-cmd")]
    [InlineData("# ENABLED=yes\nENABLED=no", 3, null)]
    public async Task Linux는_안내만_한다(string ufwConf, int firewalldExit, string? expected)
    {
        var conf = _dir.File("ufw.conf");
        File.WriteAllText(conf, ufwConf);
        _runner.Respond = (_, _) => new CommandResult(firewalldExit, "", "");
        var firewall = new LinuxFirewall(_runner, conf, "/usr/bin/systemctl");
        var notice = await firewall.OpenAsync(Sample.Adapter("eth0"), Sample.Server, default);
        if (expected is null) Assert.Null(notice);
        else Assert.StartsWith($"sudo {expected} ", notice);
        await firewall.CloseAsync(default);
        Assert.All(_runner.Calls, c => Assert.Equal("/usr/bin/systemctl is-active --quiet firewalld", c));
    }
}
