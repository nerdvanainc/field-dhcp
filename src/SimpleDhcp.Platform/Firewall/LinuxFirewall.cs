using System.Net;
using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

/// <summary>규칙은 바꾸지 않고, 막을 수 있는 방화벽이 켜져 있으면 허용 명령을 알려 준다.</summary>
internal sealed class LinuxFirewall(ICommandRunner runner, string ufwConf, string? systemctl) : IFirewall
{
    public async Task<string?> OpenAsync(AdapterInfo a, IPAddress serverAddress, CancellationToken c)
    {
        var commands = new List<string>();
        if (IsUfwEnabled()) commands.Add($"sudo ufw allow in on {a.Id} to any port 67 proto udp");
        if (await IsFirewalldActiveAsync(runner, systemctl, c).ConfigureAwait(false))
            commands.Add("sudo firewall-cmd --add-port=67/udp");
        return commands.Count == 0 ? null : string.Join('\n', commands);
    }

    public Task CloseAsync(string adapterId, CancellationToken c) => Task.CompletedTask;

    public Task CleanAsync(IReadOnlyList<string> adapterIds, CancellationToken c) => Task.CompletedTask;

    public static async Task<bool> IsFirewalldActiveAsync(ICommandRunner runner, string? systemctl, CancellationToken c)
    {
        if (systemctl is null) return false;
        return (await runner.RunAsync(systemctl, ["is-active", "--quiet", "firewalld"], c).ConfigureAwait(false)).ExitCode == 0;
    }

    private bool IsUfwEnabled()
    {
        try
        {
            return File.ReadLines(ufwConf).Any(l => l.Trim().Equals("ENABLED=yes", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
