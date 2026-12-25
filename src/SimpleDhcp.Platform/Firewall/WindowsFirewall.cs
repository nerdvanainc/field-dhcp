using System.Globalization;
using System.Net;
using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

/// <summary>netsh 규칙 하나를 정해진 이름으로 다룬다. 출력은 언어에 따라 달라 종료 코드만 본다.</summary>
internal sealed class WindowsFirewallRule(ICommandRunner runner, string netsh, string name)
{
    public async Task AddAsync(IReadOnlyList<string> settings, CancellationToken c)
    {
        // 강제 종료로 남은 규칙이 있으면 겹치지 않게 먼저 지운다
        await RunAsync("delete", [], c).ConfigureAwait(false);
        var result = await RunAsync("add", ["dir=in", "action=allow", "protocol=UDP", .. settings], c).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new CommandFailedException("Adding the firewall rule", result);
    }

    public async Task RemoveAsync(CancellationToken c)
    {
        var result = await RunAsync("delete", [], c).ConfigureAwait(false);
        if (result.ExitCode == 0) return;
        // 지울 규칙이 없어도 실패 코드가 온다
        if ((await RunAsync("show", [], c).ConfigureAwait(false)).ExitCode == 0)
            throw new CommandFailedException("Removing the firewall rule", result);
    }

    private Task<CommandResult> RunAsync(string verb, IReadOnlyList<string> extra, CancellationToken c)
        => runner.RunAsync(netsh, ["advfirewall", "firewall", verb, "rule", $"name={name}", .. extra], c);
}

/// <summary>규칙은 어댑터별이다. 이름 뒤에 어댑터 ID를 붙여 자기 규칙만 지울 수 있게 한다.</summary>
internal sealed class WindowsFirewall(ICommandRunner runner, string netsh, string program) : IFirewall
{
    /// <summary>접두사이며, 어댑터를 나누기 전 버전이 쓰던 이름이기도 하다.</summary>
    public const string ServerRule = "SimpleDhcp-DHCP-Server", ProbeRule = "SimpleDhcp-DHCP-Probe";
    public const string TimeRule = "SimpleDhcp-NTP-Server", TftpRule = "SimpleDhcp-TFTP-Server";

    public static string RuleName(string prefix, string adapterId) => $"{prefix}-{adapterId}";

    public async Task<string?> OpenAsync(AdapterInfo a, IPAddress serverAddress, CancellationToken c)
    {
        // 장비의 요청은 브로드캐스트, 갱신은 서버 주소로 온다. 이 둘만 열어 다른 어댑터를 뺀다
        await Rule(RuleName(ServerRule, a.Id)).AddAsync(
            ["localport=67", $"localip={serverAddress},255.255.255.255", $"program={program}", "profile=any", "enable=yes"], c)
            .ConfigureAwait(false);
        return null;
    }

    public async Task CloseAsync(string adapterId, CancellationToken c)
    {
        await Rule(RuleName(ServerRule, adapterId)).RemoveAsync(c).ConfigureAwait(false);
        await Rule(RuleName(ProbeRule, adapterId)).RemoveAsync(c).ConfigureAwait(false);
    }

    public Task<string?> OpenTimeServerAsync(AdapterInfo a, IPAddress serverAddress, int prefix, CancellationToken c)
        => OpenForSubnetAsync(RuleName(TimeRule, a.Id), 123, serverAddress, prefix, c);

    public Task CloseTimeServerAsync(string adapterId, CancellationToken c) => Rule(RuleName(TimeRule, adapterId)).RemoveAsync(c);

    // 자료 전송은 화면 프로세스가 먼저 보내므로 전송 포트의 규칙은 만들지 않는다
    public Task<string?> OpenTftpServerAsync(AdapterInfo a, IPAddress serverAddress, int prefix, CancellationToken c)
        => OpenForSubnetAsync(RuleName(TftpRule, a.Id), 69, serverAddress, prefix, c);

    public Task CloseTftpServerAsync(string adapterId, CancellationToken c) => Rule(RuleName(TftpRule, adapterId)).RemoveAsync(c);

    /// <summary>서버 주소의 포트 하나를 그 대역에서만 받게 연다.</summary>
    private async Task<string?> OpenForSubnetAsync(string name, int port, IPAddress serverAddress, int prefix, CancellationToken c)
    {
        var network = Ipv4.FromUInt(Ipv4.ToUInt(serverAddress) & Ipv4.Mask(prefix));
        await Rule(name).AddAsync(
            [string.Create(CultureInfo.InvariantCulture, $"localport={port}"), $"localip={serverAddress}",
                string.Create(CultureInfo.InvariantCulture, $"remoteip={network}/{prefix}"),
                $"program={program}", "profile=any", "enable=yes"], c).ConfigureAwait(false);
        return null;
    }

    public Task CleanAsync(IReadOnlyList<string> adapterIds, CancellationToken c)
    {
        // netsh에는 와일드카드 삭제가 없고 출력은 언어에 따라 달라 읽을 수 없다. 이름을 만들어 하나씩 지운다
        var names = adapterIds.Distinct()
            .SelectMany(id => new[] { RuleName(ServerRule, id), RuleName(ProbeRule, id), RuleName(TimeRule, id), RuleName(TftpRule, id) })
            .Prepend(ProbeRule).Prepend(ServerRule);
        // netsh는 하나에 시간이 걸려 함께 돌린다
        return Task.WhenAll(names.Select(n => Rule(n).RemoveAsync(c)).ToList());
    }

    private WindowsFirewallRule Rule(string name) => new(runner, netsh, name);
}
