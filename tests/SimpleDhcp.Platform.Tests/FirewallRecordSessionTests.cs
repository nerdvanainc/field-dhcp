namespace SimpleDhcp.Platform.Tests;

/// <summary>규칙을 추가하기 전에 적고, 모두 지운 것을 확인한 뒤에 뺀다.</summary>
public sealed class FirewallRecordSessionTests : IAsyncLifetime
{
    private const string Id = Sample.WinId, Gone = "{99999999-2222-3333-4444-555555555555}";
    private readonly Rig _rig = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _rig.DisposeAsync();

    private ServerManager Manager => _rig.Session;
    private IReadOnlyList<string> Records => _rig.Store.FirewallAdapters;
    private Task<bool> Start() => Manager.StartAsync(Rig.Request());
    /// <summary>PC에 고정 IP가 있어 주소를 넣지 않는 어댑터.</summary>
    private void UseStaticAddress() => _rig.Adapters.Set(Sample.Adapter(address: Sample.Server));

    [Fact]
    public async Task 검사_규칙보다_먼저_적고_중지하면_뺀다()
    {
        UseStaticAddress();
        Assert.True(await Start());
        var log = _rig.Steps.Log.ToList();
        Assert.InRange(log.IndexOf("fw-record"), 0, log.IndexOf("detect") - 1);
        Assert.Equal([Id], Records);
        Assert.Empty(_rig.Store.Entries);

        await Manager.StopAsync();
        Assert.False(_rig.Store.Exists);
    }

    [Fact]
    public async Task 적지_못하면_규칙을_추가하지_않는다()
    {
        _rig.Steps.Fail["fw-record"] = new IOException("disk full");
        Assert.False(await Start());
        Assert.Equal(ErrorCodes.SaveFailed, Assert.Single(_rig.Errors));
        Assert.Equal((0, 0, 0), (_rig.Steps.Count("detect"), _rig.Steps.Count("open"), _rig.Steps.Count("apply")));
    }

    [Theory]
    [InlineData("close")]
    [InlineData("close-time")]
    [InlineData("close-tftp")]
    public async Task 지우지_못하면_주소를_되돌려도_기록은_남는다(string step)
    {
        var request = Rig.Request();
        Assert.True(await Manager.StartAsync(request with { Config = request.Config with { TimeServer = true, Tftp = true, BootFile = "a.bin" } }));
        _rig.Steps.Fail[step] = new IOException("netsh");
        await Manager.StopAsync();
        Assert.Empty(_rig.Store.Entries);
        Assert.Equal([Id], Records);
        Assert.Equal(SessionState.Faulted, Manager.GetState(Id));

        _rig.Steps.Fail.Clear();
        Assert.True(await Manager.RestoreAsync());
        Assert.False(_rig.Store.Exists);
        Assert.Equal(SessionState.Stopped, Manager.GetState(Id));
    }

    [Fact]
    public async Task 시작에_실패해도_검사_규칙을_지운_것을_확인하고_뺀다()
    {
        _rig.Detector.Result = new(OtherServerStatus.Found, IPAddress.Parse("192.168.100.9"), null);
        Assert.False(await Start());
        Assert.Equal(1, _rig.Steps.Count("close"));
        Assert.Empty(Records);
    }

    [Fact]
    public async Task 다음_시작은_사라진_어댑터의_규칙도_지운다()
    {
        _rig.Store.SetFirewallAdapter(Gone, true);
        Assert.True(await Start());
        Assert.Contains(Gone, Assert.Single(_rig.Firewall.Cleaned));
        Assert.Equal([Id], Records);
    }

    [Fact]
    public async Task 정리에_실패하면_기록을_남긴다()
    {
        _rig.Store.SetFirewallAdapter(Gone, true);
        _rig.Store.SetFirewallAdapter(Id, true);
        _rig.Steps.Fail["clean"] = new IOException("netsh");
        Assert.True(await Start());
        await Manager.StopAsync();
        // 앞서 남은 시간 서버 규칙 등은 이번 중지로 지워졌는지 알 수 없다
        Assert.Equal(new[] { Id, Gone }.Order(), Records.Order());

        // 다음 시작이 다시 정리한다
        _rig.Steps.Fail.Clear();
        Assert.True(await Start());
        await Manager.StopAsync();
        Assert.False(_rig.Store.Exists);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 복원_명령은_방화벽_기록만_있는_것도_정리한다(bool fail)
    {
        _rig.Store.SetFirewallAdapter(Gone, true);
        if (fail) _rig.Steps.Fail["clean"] = new IOException("netsh");
        Assert.Equal(!fail, await Manager.RestoreAsync());
        Assert.Contains(Gone, Assert.Single(_rig.Firewall.Cleaned));
        Assert.Equal(fail, _rig.Store.Exists);
        Assert.Equal(fail ? [] : [NoticeCodes.RestoredFirewall], _rig.Notices);
        if (fail) Assert.Equal(ErrorCodes.FirewallCloseFailed, Assert.Single(_rig.Errors));
    }

    [Fact]
    public async Task 규칙을_만들지_않는_방화벽은_기록을_남기지_않는다()
    {
        _rig.Firewall.AddsRules = false;
        UseStaticAddress();
        Assert.True(await Start());
        Assert.False(_rig.Store.Exists);
        await Manager.StopAsync();
        Assert.Equal(0, _rig.Steps.Count("fw-record") + _rig.Steps.Count("fw-forget"));
    }

    [Fact]
    public void Linux_방화벽은_규칙을_만들지_않는다()
    {
        Assert.False(((IFirewall)new LinuxFirewall(new FakeRunner(), "ufw.conf", null)).AddsRules);
        Assert.True(((IFirewall)new WindowsFirewall(new FakeRunner(), "netsh", "app.exe")).AddsRules);
    }
}
