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
                $"{Netsh} advfirewall firewall delete rule name=SimpleDhcp-DHCP-Server-{Sample.WinId}",
                $"{Netsh} advfirewall firewall add rule name=SimpleDhcp-DHCP-Server-{Sample.WinId} dir=in action=allow protocol=UDP localport=67 "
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
        await new WindowsFirewall(_runner, Netsh, Exe).CloseAsync(Sample.WinId, default);
        Assert.Contains(_runner.Calls, c => c.Contains($"delete rule name=SimpleDhcp-DHCP-Probe-{Sample.WinId}"));
    }

    private static string[] Deleted(FakeRunner runner) => runner.Calls
        .Where(c => c.Contains(" delete rule ")).Select(c => c[(c.IndexOf("name=", StringComparison.Ordinal) + 5)..]).ToArray();

    [Fact]
    public async Task 닫기는_자기_어댑터의_규칙만_지운다()
    {
        await new WindowsFirewall(_runner, Netsh, Exe).CloseAsync(Sample.WinId, default);
        Assert.Equal([$"SimpleDhcp-DHCP-Server-{Sample.WinId}", $"SimpleDhcp-DHCP-Probe-{Sample.WinId}"], Deleted(_runner));
    }

    [Fact]
    public async Task 정리는_예전_이름과_어댑터별_규칙을_모두_지운다()
    {
        const string other = "{99999999-2222-3333-4444-555555555555}";
        await new WindowsFirewall(_runner, Netsh, Exe).CleanAsync([Sample.WinId, other, Sample.WinId], default);
        Assert.Equal(
            [
                "SimpleDhcp-DHCP-Server", "SimpleDhcp-DHCP-Probe",
                $"SimpleDhcp-DHCP-Server-{Sample.WinId}", $"SimpleDhcp-DHCP-Probe-{Sample.WinId}", $"SimpleDhcp-NTP-Server-{Sample.WinId}",
                $"SimpleDhcp-TFTP-Server-{Sample.WinId}",
                $"SimpleDhcp-DHCP-Server-{other}", $"SimpleDhcp-DHCP-Probe-{other}", $"SimpleDhcp-NTP-Server-{other}",
                $"SimpleDhcp-TFTP-Server-{other}",
            ], Deleted(_runner));
        Assert.DoesNotContain(_runner.Calls, c => c.Contains('*'));
    }

    [Fact]
    public async Task 규칙이_남았는데_지우지_못하면_알린다()
    {
        _runner.Respond = (_, args) => args[2] == "delete" ? new CommandResult(1, "", "") : new CommandResult(0, "", "");
        await Assert.ThrowsAsync<CommandFailedException>(() => new WindowsFirewall(_runner, Netsh, Exe).CloseAsync(Sample.WinId, default));
    }

    [Fact]
    public async Task 시간_서버_규칙은_어댑터별이고_원격을_대역으로_한정한다()
    {
        var firewall = new WindowsFirewall(_runner, Netsh, Exe);
        Assert.Null(await firewall.OpenTimeServerAsync(Sample.Adapter(), IPAddress.Parse("192.168.101.7"), 24, default));
        Assert.Equal(
            [
                $"{Netsh} advfirewall firewall delete rule name=SimpleDhcp-NTP-Server-{Sample.WinId}",
                $"{Netsh} advfirewall firewall add rule name=SimpleDhcp-NTP-Server-{Sample.WinId} dir=in action=allow protocol=UDP localport=123 "
                    + $"localip=192.168.101.7 remoteip=192.168.101.0/24 program={Exe} profile=any enable=yes",
            ], _runner.Calls);
        _runner.Calls.Clear();
        await firewall.CloseTimeServerAsync(Sample.WinId, default);
        Assert.Equal([$"SimpleDhcp-NTP-Server-{Sample.WinId}"], Deleted(_runner));
    }

    [Fact]
    public async Task TFTP_규칙은_어댑터별이고_69번과_그_대역만_연다()
    {
        var firewall = new WindowsFirewall(_runner, Netsh, Exe);
        Assert.Null(await firewall.OpenTftpServerAsync(Sample.Adapter(), IPAddress.Parse("192.168.101.7"), 24, default));
        Assert.Equal(
            [
                $"{Netsh} advfirewall firewall delete rule name=SimpleDhcp-TFTP-Server-{Sample.WinId}",
                $"{Netsh} advfirewall firewall add rule name=SimpleDhcp-TFTP-Server-{Sample.WinId} dir=in action=allow protocol=UDP localport=69 "
                    + $"localip=192.168.101.7 remoteip=192.168.101.0/24 program={Exe} profile=any enable=yes",
            ], _runner.Calls);
        _runner.Calls.Clear();
        await firewall.CloseTftpServerAsync(Sample.WinId, default);
        Assert.Equal([$"SimpleDhcp-TFTP-Server-{Sample.WinId}"], Deleted(_runner));
    }

    [Fact]
    public async Task Linux는_TFTP_허용_명령을_안내한다()
    {
        var conf = _dir.File("ufw.conf");
        File.WriteAllText(conf, "ENABLED=yes");
        _runner.Respond = (_, _) => new CommandResult(0, "", "");
        var firewall = new LinuxFirewall(_runner, conf, "/usr/bin/systemctl");
        var notice = await firewall.OpenTftpServerAsync(Sample.Adapter("eth0"), Sample.Server, 24, default);
        Assert.Equal("sudo ufw allow in on eth0 from 192.168.100.0/24 to any port 69 proto udp\nsudo firewall-cmd --add-port=69/udp", notice);
        await firewall.CloseTftpServerAsync("eth0", default);
        Assert.All(_runner.Calls, c => Assert.Equal("/usr/bin/systemctl is-active --quiet firewalld", c));
    }

    [Fact]
    public async Task Linux는_시간_서버_허용_명령을_안내한다()
    {
        var conf = _dir.File("ufw.conf");
        File.WriteAllText(conf, "ENABLED=yes");
        _runner.Respond = (_, _) => new CommandResult(0, "", "");
        var firewall = new LinuxFirewall(_runner, conf, "/usr/bin/systemctl");
        var notice = await firewall.OpenTimeServerAsync(Sample.Adapter("eth0"), Sample.Server, 24, default);
        Assert.Equal("sudo ufw allow in on eth0 from 192.168.100.0/24 to any port 123 proto udp\nsudo firewall-cmd --add-port=123/udp", notice);
        await firewall.CloseTimeServerAsync("eth0", default);
        Assert.All(_runner.Calls, c => Assert.Equal("/usr/bin/systemctl is-active --quiet firewalld", c));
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
        await firewall.CloseAsync("eth0", default);
        await firewall.CleanAsync(["eth0"], default);
        Assert.All(_runner.Calls, c => Assert.Equal("/usr/bin/systemctl is-active --quiet firewalld", c));
    }
}
