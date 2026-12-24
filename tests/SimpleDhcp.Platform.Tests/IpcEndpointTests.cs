using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SimpleDhcp.Platform.Tests;

public sealed partial class IpcEndpointTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUid();

    /// <summary>시험은 같은 사용자라 화면 쪽이 기대하는 uid도 자신이다.</summary>
    internal static uint CurrentUid => OperatingSystem.IsWindows() ? 0 : GetEffectiveUid();

    private static int Pid => Environment.ProcessId;

    [Fact]
    public async Task 서로_확인하면_양방향으로_주고받는다()
    {
        using var listener = IpcEndpoint.Listen(CurrentUid);
        var connect = IpcEndpoint.ConnectAsync(listener.Address, Pid, CurrentUid, None);
        await using var server = await listener.AcceptAsync(Pid, None);
        await using var client = await connect;
        Assert.NotNull(server);
        Assert.NotNull(client);
        var read = new LineChannel(server).ReadAsync(None);
        // 읽기가 걸려 있어도 반대 방향으로 쓸 수 있어야 한다
        await new LineChannel(server).WriteAsync(new StopCommand(1), None);
        await new LineChannel(client).WriteAsync(new RestoreCommand(2), None);
        Assert.IsType<RestoreCommand>(await read);
        Assert.IsType<StopCommand>(await new LineChannel(client).ReadAsync(None));
    }

    [Fact]
    public async Task 화면_쪽은_다른_상대를_거부한다()
    {
        // Windows는 PID, Linux는 uid로 확인한다
        using var listener = IpcEndpoint.Listen(CurrentUid + 1);
        var connect = IpcEndpoint.ConnectAsync(listener.Address, Pid, CurrentUid, None);
        Assert.Null(await listener.AcceptAsync(Pid + 1, None));
        (await connect)?.Dispose();
    }

    [Fact]
    public async Task 권한_쪽은_다른_상대를_거부한다()
    {
        using var listener = IpcEndpoint.Listen(CurrentUid);
        Assert.Null(await IpcEndpoint.ConnectAsync(listener.Address, Pid + 1, CurrentUid + 1, None));
    }

    [Fact]
    public async Task 이름은_매번_다르고_연결은_하나만_받는다()
    {
        using var first = IpcEndpoint.Listen(CurrentUid);
        using var second = IpcEndpoint.Listen(CurrentUid);
        Assert.NotEqual(first.Address, second.Address);

        var connect = IpcEndpoint.ConnectAsync(first.Address, Pid, CurrentUid, None);
        await using var server = await first.AcceptAsync(Pid, None);
        await using var client = await connect;
        using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<Exception>(async () => await IpcEndpoint.ConnectAsync(first.Address, Pid, CurrentUid, limit.Token));
    }

    [Fact]
    public void Linux_소켓은_0700_폴더_안에_두고_닫으면_지운다()
    {
        if (OperatingSystem.IsWindows()) return;
        var listener = IpcEndpoint.Listen(CurrentUid);
        var folder = Path.GetDirectoryName(listener.Address)!;
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
        listener.Dispose();
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void Windows_파이프는_현재_사용자와_관리자만_허용하고_원격을_거부한다()
    {
        if (OperatingSystem.IsWindows()) CheckSecurity();
    }

    [SupportedOSPlatform("windows")]
    private static void CheckSecurity()
    {
        var rules = IpcEndpoint.CreatePipeSecurity().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>().ToDictionary(r => r.IdentityReference.Value, r => r);
        Assert.Equal(3, rules.Count);
        Assert.Equal(AccessControlType.Deny, rules["S-1-5-2"].AccessControlType); // NETWORK
        Assert.Equal(AccessControlType.Allow, rules["S-1-5-32-544"].AccessControlType);
        Assert.Equal(AccessControlType.Allow, rules[WindowsIdentity.GetCurrent().User!.Value].AccessControlType);

        using var listener = IpcEndpoint.Listen(0);
        Assert.Matches(@"^SimpleDhcp-[0-9a-f]{32}$", listener.Address);
    }
}
