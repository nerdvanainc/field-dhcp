using System.Net;
using System.Text.RegularExpressions;
using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

/// <summary>NetworkManager가 관리하는 장치는 메모리에만 있는 임시 프로필을, 아니면 ip 명령을 쓴다.</summary>
internal sealed partial class LinuxAddressConfigurator(ICommandRunner runner, string ip, string? nmcli) : IAddressConfigurator
{
    private const string ProfilePrefix = "simple-dhcp-temp-";
    private const int MaxLabel = 15; // IFNAMSIZ - 1

    private readonly Lock _gate = new();
    private readonly HashSet<(string, IPAddress)> _added = [];

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.\-]{0,14}\z")]
    private static partial Regex DeviceName();

    public async Task<SavedAddress> CaptureAsync(AdapterInfo a, CancellationToken c)
    {
        var device = Device(a.Id);
        if (!IsManaged(await StateAsync(device, c).ConfigureAwait(false)))
            return new SavedAddress(device, a.Name, AddressMethod.IpCommand, [], null);
        var previous = await ActiveUuidAsync(device, c).ConfigureAwait(false);
        // 남아 있던 우리 프로필은 되돌릴 대상이 아니다
        if (previous is not null && (await ProfilesAsync(device, c).ConfigureAwait(false)).Contains(previous)) previous = null;
        return new SavedAddress(device, a.Name, AddressMethod.NetworkManager, [], previous);
    }

    public async Task ApplyAsync(AdapterInfo a, IPAddress address, int prefix, CancellationToken c)
    {
        var device = Device(a.Id);
        AddressRules.Require(address, prefix);
        var state = await StateAsync(device, c).ConfigureAwait(false);
        if (!IsManaged(state))
        {
            await AddWithIpAsync(device, address, prefix, c).ConfigureAwait(false);
            return;
        }
        if (state == "unavailable") throw new InvalidOperationException($"No link on {device}. Connect the cable first.");

        // 링크가 끊겼다 붙은 뒤 다시 부를 수 있게 남은 프로필부터 지운다
        await DeleteProfilesAsync(await ProfilesAsync(device, c).ConfigureAwait(false), c).ConfigureAwait(false);
        var name = ProfilePrefix + device;
        await NmAsync("Creating the temporary profile", c,
            "connection", "add", "save", "no", "type", "ethernet", "con-name", name, "ifname", device,
            "connection.autoconnect", "no", "ipv4.method", "manual", "ipv4.addresses", $"{address}/{prefix}",
            "ipv4.never-default", "yes", "ipv6.method", "link-local").ConfigureAwait(false);
        try
        {
            await NmAsync("Activating the temporary profile", c, "--wait", "10", "connection", "up", "id", name).ConfigureAwait(false);
        }
        catch
        {
            await DeleteProfilesAsync(await ProfilesAsync(device, CancellationToken.None).ConfigureAwait(false), CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
    }

    public Task AddTemporaryAsync(AdapterInfo a, IPAddress address, int prefix, CancellationToken c)
    {
        AddressRules.Require(address, prefix);
        return AddWithIpAsync(Device(a.Id), address, prefix, c);
    }

    public async Task RemoveTemporaryAsync(AdapterInfo a, IPAddress address, CancellationToken c)
    {
        var device = Device(a.Id);
        lock (_gate)
            if (!_added.Contains((device, address))) return;
        var label = Label(device);
        foreach (var line in await AddressesAsync(device, c).ConfigureAwait(false) ?? [])
            if (line.Address.Equals(address) && (label is null || line.Label == label))
                await DeleteAsync(device, line.Address, line.PrefixLength, c).ConfigureAwait(false);
        lock (_gate) _added.Remove((device, address));
    }

    public async Task RestoreAsync(SavedAddress saved, CancellationToken c)
    {
        if (saved.Method is not (AddressMethod.NetworkManager or AddressMethod.IpCommand))
            throw new InvalidOperationException($"Restore method is not supported on Linux: {saved.Method}");
        var device = Device(saved.AdapterId);
        var label = Label(device);

        IReadOnlyList<string> profiles = [];
        string? active = null;
        var managed = false;
        if (saved.Method == AddressMethod.NetworkManager && nmcli is not null)
        {
            // NetworkManager가 꺼졌으면 메모리의 임시 프로필도 사라진 상태다
            managed = await StateAsync(device, c).ConfigureAwait(false) is not null;
            if (managed)
            {
                profiles = await ProfilesAsync(device, c).ConfigureAwait(false);
                active = await ActiveUuidAsync(device, c).ConfigureAwait(false);
            }
        }
        var ours = active is not null && profiles.Contains(active);

        foreach (var line in await AddressesAsync(device, c).ConfigureAwait(false) ?? [])
        {
            if (!saved.Addresses.Any(a => a.Address.Equals(line.Address) && a.PrefixLength == line.PrefixLength)) continue;
            // 추가한 주소는 수명이 없다. dynamic이면 DHCP로 받은 것이다
            if (line.Dynamic) continue;
            // 표시를 붙일 수 있는 장치는 표시가 있는 것만, 아니면 사용자의 연결에 설정되어 있지 않은 것만 지운다
            var mine = label is not null ? line.Label == label
                : saved.Method == AddressMethod.IpCommand || ours || active is null
                  || (managed && !await IsConfiguredAsync(active, line.Address, c).ConfigureAwait(false));
            if (mine) await DeleteAsync(device, line.Address, line.PrefixLength, c).ConfigureAwait(false);
        }

        if (!managed) return;
        await DeleteProfilesAsync(profiles, c).ConfigureAwait(false);
        if (saved.PreviousConnection is not { } previous || previous == active) return;
        // 프로필을 지운 직후에 중단된 경우: 장치에 연결이 없으면 원래 것을 켠다
        if (profiles.Count == 0 && (saved.Addresses.Count == 0 || active is not null)) return;
        if (!Guid.TryParseExact(previous, "D", out _)) throw new ArgumentException("Invalid connection UUID");

        var up = await RunAsync(nmcli!, c, "--wait", "10", "connection", "up", "uuid", previous).ConfigureAwait(false);
        if (up.ExitCode == 0) return;
        // 망에 DHCP 서버가 없으면 시간 초과나 실패로 끝난다. 되돌리기의 조건은 IP를 얻는 것이 아니라 우리가 넣은 것이 없는 것이다
        if ((await ProfilesAsync(device, c).ConfigureAwait(false)).Count > 0
            || !await IsClearedAsync(device, saved, previous, c).ConfigureAwait(false))
            throw new CommandFailedException("Reactivating the previous connection", up);
        // 활성 목록에는 활성화 중인 연결도 있다
        if (await ActiveUuidAsync(device, c).ConfigureAwait(false) != previous)
            System.Diagnostics.Trace.TraceWarning("The previous connection of {0} was not reactivated (exit code {1})", device, up.ExitCode);
    }

    /// <summary>넣은 주소가 남지 않은 것이 확인되었는지.</summary>
    private async Task<bool> IsClearedAsync(string device, SavedAddress saved, string previous, CancellationToken c)
    {
        if (await AddressesAsync(device, c).ConfigureAwait(false) is not { } lines) return false;
        var label = Label(device);
        foreach (var line in lines)
        {
            if (line.Dynamic || !saved.Addresses.Any(a => a.Address.Equals(line.Address) && a.PrefixLength == line.PrefixLength))
                continue;
            // 표시가 없는 것은 원래 연결에 설정된 주소일 수 있다
            if ((label is not null && line.Label == label)
                || !await IsConfiguredAsync(previous, line.Address, c).ConfigureAwait(false)) return false;
        }
        return true;
    }

    private async Task AddWithIpAsync(string device, IPAddress address, int prefix, CancellationToken c)
    {
        var lines = await AddressesAsync(device, c).ConfigureAwait(false)
            ?? throw new IOException($"Cannot read addresses of {device}");
        if (lines.Any(l => l.Address.Equals(address))) throw new AddressAlreadyPresentException(address);
        string[] args = ["addr", "add", $"{address}/{prefix}", "dev", device];
        if (Label(device) is { } label) args = [.. args, "label", label];
        var result = await runner.RunAsync(ip, args, c).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new CommandFailedException("ip addr add", result);
        lock (_gate) _added.Add((device, address));
    }

    /// <summary>장치가 없으면 null.</summary>
    private async Task<IReadOnlyList<IpAddressLine>?> AddressesAsync(string device, CancellationToken c)
    {
        var result = await runner.RunAsync(ip, ["-4", "-o", "addr", "show", "dev", device], c).ConfigureAwait(false);
        return result.ExitCode == 0 ? IpOutput.Parse(result.Output) : null;
    }

    private async Task DeleteAsync(string device, IPAddress address, int prefix, CancellationToken c)
    {
        var result = await runner.RunAsync(ip, ["addr", "del", $"{address}/{prefix}", "dev", device], c).ConfigureAwait(false);
        if (result.ExitCode == 0) return;
        if ((await AddressesAsync(device, c).ConfigureAwait(false))?.Any(l => l.Address.Equals(address)) == true)
            throw new CommandFailedException("ip addr del", result);
    }

    /// <summary>추가한 주소를 알아보기 위한 표시. 장치 이름이 길면 붙일 수 없다.</summary>
    private static string? Label(string device) => device.Length + 2 <= MaxLabel ? device + ":s" : null;

    private static bool IsManaged(string? state) => state is not (null or "unmanaged");

    /// <summary>NetworkManager의 장치 상태. NetworkManager가 없거나 장치를 모르면 null.</summary>
    private async Task<string?> StateAsync(string device, CancellationToken c)
    {
        if (nmcli is null) return null;
        var result = await RunAsync(nmcli, c, "-t", "-f", "DEVICE,STATE", "device", "status").ConfigureAwait(false);
        return result.ExitCode != 0 ? null : Rows(result.Output).FirstOrDefault(r => r.Count == 2 && r[0] == device)?[1];
    }

    private async Task<string?> ActiveUuidAsync(string device, CancellationToken c)
    {
        var result = await NmAsync("Listing active connections", c, "-t", "-f", "UUID,DEVICE", "connection", "show", "--active")
            .ConfigureAwait(false);
        var uuid = Rows(result.Output).FirstOrDefault(r => r.Count == 2 && r[1] == device)?[0];
        return Guid.TryParseExact(uuid, "D", out _) ? uuid : null;
    }

    private async Task<bool> IsConfiguredAsync(string uuid, IPAddress address, CancellationToken c)
    {
        var result = await NmAsync("Reading the connection", c, "-t", "-f", "ipv4.addresses", "connection", "show", "uuid", uuid)
            .ConfigureAwait(false);
        return Rows(result.Output).Where(r => r.Count == 2)
            .SelectMany(r => r[1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Any(v => IPAddress.TryParse(v.Split('/')[0], out var configured) && configured.Equals(address));
    }

    private async Task<IReadOnlyList<string>> ProfilesAsync(string device, CancellationToken c)
    {
        var result = await NmAsync("Listing connections", c, "-t", "-f", "NAME,UUID", "connection", "show").ConfigureAwait(false);
        return Rows(result.Output).Where(r => r.Count == 2 && r[0] == ProfilePrefix + device && Guid.TryParseExact(r[1], "D", out _))
            .Select(r => r[1]).ToList();
    }

    private async Task DeleteProfilesAsync(IReadOnlyList<string> uuids, CancellationToken c)
    {
        foreach (var uuid in uuids)
            await NmAsync("Deleting the temporary profile", c, "connection", "delete", "uuid", uuid).ConfigureAwait(false);
    }

    private Task<CommandResult> RunAsync(string file, CancellationToken c, params string[] args) => runner.RunAsync(file, args, c);

    private async Task<CommandResult> NmAsync(string what, CancellationToken c, params string[] args)
    {
        var result = await runner.RunAsync(nmcli!, args, c).ConfigureAwait(false);
        return result.ExitCode == 0 ? result : throw new CommandFailedException(what, result);
    }

    /// <summary>nmcli -t 출력. 값 안의 ':'와 '\'는 '\'로 이스케이프된다.</summary>
    internal static IEnumerable<IReadOnlyList<string>> Rows(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = new List<string>();
            var field = new System.Text.StringBuilder();
            for (var i = 0; i < line.Length; i++)
            {
                if (line[i] == '\\' && i + 1 < line.Length) field.Append(line[++i]);
                else if (line[i] == ':')
                {
                    fields.Add(field.ToString());
                    field.Clear();
                }
                else field.Append(line[i]);
            }
            fields.Add(field.ToString().TrimEnd('\r'));
            yield return fields;
        }
    }

    private static string Device(string name)
        => DeviceName().IsMatch(name) ? name : throw new ArgumentException("Invalid network device name");
}
