using System.Net;
using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

/// <summary>netsh 규칙 하나를 고정된 이름으로 다룬다. 출력은 언어에 따라 달라 종료 코드만 본다.</summary>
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

internal sealed class WindowsFirewall(ICommandRunner runner, string netsh, string program) : IFirewall
{
    public const string ServerRule = "SimpleDhcp-DHCP-Server", ProbeRule = "SimpleDhcp-DHCP-Probe";

    public async Task<string?> OpenAsync(AdapterInfo a, IPAddress serverAddress, CancellationToken c)
    {
        // 장비의 요청은 브로드캐스트, 갱신은 서버 주소로 온다. 이 둘만 열어 다른 어댑터를 뺀다
        await new WindowsFirewallRule(runner, netsh, ServerRule).AddAsync(
            ["localport=67", $"localip={serverAddress},255.255.255.255", $"program={program}", "profile=any", "enable=yes"], c)
            .ConfigureAwait(false);
        return null;
    }

    public async Task CloseAsync(CancellationToken c)
    {
        await new WindowsFirewallRule(runner, netsh, ServerRule).RemoveAsync(c).ConfigureAwait(false);
        await new WindowsFirewallRule(runner, netsh, ProbeRule).RemoveAsync(c).ConfigureAwait(false);
    }
}
