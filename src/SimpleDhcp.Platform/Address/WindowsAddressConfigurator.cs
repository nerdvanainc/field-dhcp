using System.ComponentModel;
using System.Net;
using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

/// <summary>원래 설정을 둔 채 임시 주소를 더하고 뺀다.</summary>
internal sealed class WindowsAddressConfigurator(
    IWindowsIpApi api, Func<string, IPAddress, bool> isPersisted, Func<TimeSpan, CancellationToken, Task> delay) : IAddressConfigurator
{
    private const int NotFound = 1168, AlreadyExists = 5010;
    private const int Polls = 40; // 250ms x 40 = 10초
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly Lock _gate = new();
    private readonly HashSet<(Guid, IPAddress)> _added = [];

    public Task<SavedAddress> CaptureAsync(AdapterInfo a, CancellationToken c)
    {
        c.ThrowIfCancellationRequested();
        Id(a.Id);
        return Task.FromResult(new SavedAddress(a.Id, a.Name, AddressMethod.WindowsTemporary, [], null));
    }

    public Task ApplyAsync(AdapterInfo a, IPAddress address, int prefix, CancellationToken c) => AddAsync(a, address, prefix, c);

    public Task AddTemporaryAsync(AdapterInfo a, IPAddress address, int prefix, CancellationToken c) => AddAsync(a, address, prefix, c);

    private async Task AddAsync(AdapterInfo a, IPAddress address, int prefix, CancellationToken cancel)
    {
        AddressRules.Require(address, prefix);
        var id = Id(a.Id);
        cancel.ThrowIfCancellationRequested();
        var code = api.Add(id, address, prefix);
        if (code == AlreadyExists) throw new AddressAlreadyPresentException(address);
        if (code != 0) throw new Win32Exception(code, $"CreateUnicastIpAddressEntry failed with error {code}");
        lock (_gate) _added.Add((id, address));
        try
        {
            await WaitUsableAsync(id, address, cancel).ConfigureAwait(false);
        }
        catch
        {
            Delete(id, address);
            lock (_gate) _added.Remove((id, address));
            throw;
        }
    }

    private async Task WaitUsableAsync(Guid id, IPAddress address, CancellationToken cancel)
    {
        for (var i = 0; ; i++)
        {
            var state = api.GetState(id, address)
                ?? throw new IOException($"Address disappeared while waiting: {address}");
            if (state == DadState.Duplicate) throw new AddressConflictException(address);
            // Deprecated는 링크가 없는 상태다. 연결되면 Preferred가 된다
            if (state is DadState.Preferred or DadState.Deprecated) return;
            if (i >= Polls) break;
            await delay(PollInterval, cancel).ConfigureAwait(false);
        }
        if (api.IsLinkUp(id)) throw new TimeoutException($"Address did not become usable in 10 seconds: {address}");
    }

    public Task RemoveTemporaryAsync(AdapterInfo a, IPAddress address, CancellationToken c)
    {
        var id = Id(a.Id);
        lock (_gate)
            if (!_added.Contains((id, address))) return Task.CompletedTask;
        Delete(id, address);
        lock (_gate) _added.Remove((id, address));
        return Task.CompletedTask;
    }

    public Task RestoreAsync(SavedAddress saved, CancellationToken c)
    {
        if (saved.Method != AddressMethod.WindowsTemporary)
            throw new InvalidOperationException($"Restore method is not supported on Windows: {saved.Method}");
        var id = Id(saved.AdapterId);
        Exception? failure = null;
        foreach (var added in saved.Addresses)
        {
            try
            {
                if (api.GetState(id, added.Address) is null) continue;
                // 재부팅 뒤 사용자가 같은 주소를 직접 설정했으면 그것은 사용자의 것이다
                if (isPersisted(saved.AdapterId, added.Address) || api.IsFromDhcp(id, added.Address)) continue;
                Delete(id, added.Address);
            }
            catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException)
            {
                failure ??= e; // 나머지 주소는 계속 지운다
            }
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return Task.CompletedTask;
    }

    private void Delete(Guid id, IPAddress address)
    {
        var code = api.Delete(id, address);
        if (code is not (0 or NotFound or 2)) throw new Win32Exception(code, $"DeleteUnicastIpAddressEntry failed with error {code}");
    }

    private static Guid Id(string adapterId)
        => Guid.TryParse(adapterId, out var id) ? id : throw new ArgumentException($"Invalid adapter id: {adapterId}");
}
