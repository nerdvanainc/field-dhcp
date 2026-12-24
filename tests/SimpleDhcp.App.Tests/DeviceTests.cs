using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Services;
using SimpleDhcp.Core.Storage;
using SimpleDhcp.Platform;
using static SimpleDhcp.App.Tests.Harness;

namespace SimpleDhcp.App.Tests;

public class DeviceTests
{
    private static async Task<Harness> Running()
    {
        var h = new Harness();
        await h.StartAsync();
        return h;
    }

    [Fact]
    public async Task Granted_goes_to_the_top_alerts_and_scans_on_schedule()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100", "alpha");
        h.Grant(MacB, "192.168.100.101");
        Assert.Equal([MacB, MacA], h.Vm.Cards.Select(c => c.Mac));
        Assert.Equal(2, h.Alerts.Count);
        Assert.Equal("192.168.100.100", h.Alerts[0].CopyText);
        h.Advance(20);
        h.Grant(MacA, "192.168.100.100", "alpha");
        Assert.Equal([MacA, MacB], h.Vm.Cards.Select(c => c.Mac));

        // 20초 동안 시작된 앞의 확인들을 끝낸다. 한 확인이 끝나면 밀린 것이 이어서 시작된다
        await Until(() => h.Scan.Calls.Count > 0);
        await Until(() =>
        {
            lock (h.Scan.Calls)
                foreach (var pending in h.Scan.Calls.ToList()) pending.Finish();
            return h.Vm.PendingScans == 0;
        });
        var call = await h.ScanAfter(2, Ssh);
        Assert.Contains(h.Card(MacA).Services, s => s.Info.Port == 22);
        Assert.Equal(KnownPorts.Default, call.Ports);
        Assert.NotEmpty(h.Data.Leases);
        Assert.True(h.Dirty > 0);
    }

    [Fact]
    public async Task Repeated_grant_of_the_same_address_within_ten_seconds_is_not_alerted()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        h.Advance(9);
        h.Grant(MacA, "192.168.100.100");
        h.Advance(9);
        h.Grant(MacA, "192.168.100.100");
        Assert.Single(h.Alerts);
        h.Grant(MacA, "192.168.100.101"); // IP가 바뀌면 바로 알린다
        Assert.Equal(2, h.Alerts.Count);
        h.Advance(11);
        h.Grant(MacA, "192.168.100.101");
        Assert.Equal(3, h.Alerts.Count);
    }

    [Fact]
    public async Task Renewed_updates_without_alert_move_or_rescan()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        h.Grant(MacB, "192.168.100.101");
        h.Alerts.Clear();
        h.Control.Lease(LeaseEventKind.Renewed, h.MakeLease(MacA, "192.168.100.100", "renamed"));
        Assert.Empty(h.Alerts);
        Assert.Equal([MacB, MacA], h.Vm.Cards.Select(c => c.Mac));
        Assert.Equal("renamed", h.Card(MacA).HostName);
    }

    [Fact]
    public async Task Sound_plays_once_for_alerts_within_two_seconds_and_can_be_turned_off()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        h.Grant(MacB, "192.168.100.101");
        Assert.Equal(1, h.Sound.Played);
        h.Advance(2.1);
        h.Grant(MacA, "192.168.100.102");
        Assert.Equal(2, h.Sound.Played);
        h.Data.Settings.NotifySound = false;
        h.Advance(20);
        h.Grant(MacA, "192.168.100.103");
        Assert.Equal(2, h.Sound.Played);
        Assert.Equal(4, h.Alerts.Count);
    }

    [Fact]
    public async Task Released_and_expired_cards_are_dimmed()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        h.Grant(MacB, "192.168.100.101");
        h.Control.Lease(LeaseEventKind.Released, h.MakeLease(MacA, "192.168.100.100", minutes: 0));
        Assert.True(h.Card(MacA).IsOffline);
        Assert.False(h.Card(MacB).IsOffline);
        h.Advance(3700);
        Assert.True(h.Card(MacB).IsOffline);
    }

    [Fact]
    public async Task Server_stop_cancels_scans()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        h.Advance(2);
        await Until(() => h.Scan.Calls.Count == 1);
        await h.Vm.StopAsync();
        await Until(() => h.Scan.Calls[0].Cancel.IsCancellationRequested);
        h.Advance(100);
        await Until(() => h.Vm.PendingScans == 0);
        Assert.Single(h.Scan.Calls);
        Assert.False(h.Card(MacA).CanScan);
    }

    [Fact]
    public async Task One_missing_auto_result_keeps_a_service_and_two_remove_it()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        await h.ScanAfter(2, Ssh, Http);
        await h.ScanAfter(8);
        Assert.Equal([22, 80], h.Ports(MacA));
        await h.ScanAfter(20, Ssh);
        Assert.Equal([22], h.Ports(MacA));
    }

    [Fact]
    public async Task Results_that_end_while_the_link_is_down_are_dropped()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        await h.ScanAfter(2, Ssh);
        h.Control.Tell(NoticeCodes.LinkDown, "Ethernet");
        await h.ScanAfter(8);
        await h.ScanAfter(20);
        Assert.Equal([22], h.Ports(MacA));
        // 직접 누른 확인도 버린다
        var recheck = h.Vm.RecheckAsync(h.Card(MacA));
        await Until(() => h.Scan.Calls.Count == 4);
        h.Scan.Calls[^1].Finish();
        await recheck;
        Assert.Equal([22], h.Ports(MacA));

        h.Control.Tell(NoticeCodes.LinkUp, "Ethernet");
        await h.ScanAfter(60, Http);
        Assert.Equal([22, 80], h.Ports(MacA));
    }

    [Fact]
    public async Task A_recheck_asked_by_the_user_replaces_at_once()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        await h.ScanAfter(2, Ssh, Http);
        var recheck = h.Vm.RecheckAsync(h.Card(MacA));
        await Until(() => h.Scan.Calls.Count == 2);
        h.Scan.Calls[^1].Finish(Http);
        await recheck;
        Assert.Equal([80], h.Ports(MacA));
    }

    [Fact]
    public async Task A_new_address_starts_the_service_list_over()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        await h.ScanAfter(2, Ssh);
        h.Grant(MacA, "192.168.100.100"); // 재부팅: 남긴다
        Assert.Equal([22], h.Ports(MacA));
        h.Grant(MacA, "192.168.100.105");
        Assert.Empty(h.Card(MacA).Services);
        var call = await h.ScanAfter(2, Http);
        Assert.Equal("192.168.100.105", call.Address.ToString());
        Assert.Equal([80], h.Ports(MacA));
    }

    [Fact]
    public async Task Full_scan_does_not_overlap_auto_scans_and_its_findings_survive_them()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        h.Advance(2);
        await Until(() => h.Scan.Calls.Count == 1);
        var full = h.Vm.FullScanAsync(h.Card(MacA));
        await Task.Delay(50);
        Assert.Single(h.Scan.Calls); // 자동 확인이 끝날 때까지 기다린다
        Assert.True(h.Card(MacA).IsFullScanning);
        h.Scan.Calls[0].Finish(Ssh);
        await Until(() => h.Scan.Calls.Count == 2);
        var call = h.Scan.Calls[1];
        Assert.Equal(65535, call.Ports.Count);

        h.Advance(8); // 전체 확인 중에 돌아온 자동 확인 시각
        await Task.Delay(50);
        Assert.Equal(2, h.Scan.Calls.Count);

        call.Progress(32768, 65535);
        Assert.Equal(50, h.Card(MacA).FullPercent);
        var high = new ServiceInfo(50000, ServiceKind.Unknown, false, null);
        call.Found(high);
        Assert.Equal([22, 50000], h.Ports(MacA));
        call.Finish(Ssh, high);
        await full;
        Assert.False(h.Card(MacA).IsFullScanning);

        await Until(() => h.Scan.Calls.Count == 3);
        h.Scan.Calls[2].Finish();
        await Until(() => h.Vm.PendingScans == 0);
        await h.ScanAfter(20);
        Assert.Equal([50000], h.Ports(MacA)); // 자동 목록 밖의 것은 남는다
    }

    [Fact]
    public async Task Cancelled_full_scan_keeps_what_was_found()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        var full = h.Vm.FullScanAsync(h.Card(MacA));
        await Until(() => h.Scan.Calls.Count == 1);
        h.Scan.Calls[0].Found(Http);
        h.Vm.CancelFullScan(h.Card(MacA));
        await full;
        Assert.False(h.Card(MacA).IsFullScanning);
        Assert.Equal([80], h.Ports(MacA));
    }

    [Fact]
    public async Task Service_clicks_use_only_our_address_and_port()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100", "evil host; rm");
        await h.ScanAfter(2,
            new ServiceInfo(22, ServiceKind.Ssh, true, "; shutdown"),
            new ServiceInfo(2222, ServiceKind.Ssh, true, null),
            new ServiceInfo(2323, ServiceKind.Telnet, true, null),
            new ServiceInfo(8080, ServiceKind.Http, true, "http://evil"),
            new ServiceInfo(8443, ServiceKind.Https, false, null),
            new ServiceInfo(502, ServiceKind.Modbus, false, null));
        foreach (var service in h.Card(MacA).Services.ToList()) await h.Vm.UseServiceAsync(h.Card(MacA), service);

        Assert.Equal(["ssh 192.168.100.100", "ssh -p 2222 192.168.100.100", "telnet 192.168.100.100 2323"], h.Copied);
        Assert.Equal(["http://192.168.100.100:8080/", "https://192.168.100.100:8443/"], h.Opened.Select(u => u.AbsoluteUri));
        Assert.False(h.Card(MacA).Services.Single(s => s.Info.Port == 8443).Confirmed);
    }

    [Fact]
    public async Task Alias_reservation_and_forget_are_stored()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        var card = h.Card(MacA);
        h.Vm.BeginEdit(card);
        card.EditText = "  bench  ";
        h.Vm.CommitEdit(card);
        Assert.Equal("bench", card.Alias);
        Assert.Equal("bench", h.Data.Aliases[MacA.ToString()]);

        await h.Vm.ToggleReservationAsync(card);
        Assert.True(card.IsReserved);
        Assert.Equal("192.168.100.100", h.Data.Reservations[MacA.ToString()]);
        Assert.Equal("192.168.100.100", h.Control.Reservations[^1][MacA].ToString());
        await h.Vm.ToggleReservationAsync(card);
        Assert.Empty(h.Data.Reservations);

        h.Vm.Forget(card);
        Assert.Empty(h.Vm.Cards);
        Assert.Empty(h.Data.Leases);
        Assert.Empty(h.Data.Aliases);
    }

    [Fact]
    public void Saved_leases_become_cards_newest_first_and_expired_ones_dim()
    {
        var data = new AppData();
        var now = new DateTimeOffset(2026, 3, 2, 12, 0, 0, TimeSpan.Zero);
        data.Leases.Add(new LeaseRecord { Mac = MacA.ToString(), Address = "192.0.2.11", GrantedAt = now.AddDays(-2), ExpiresAt = now.AddDays(-1) });
        data.Leases.Add(new LeaseRecord { Mac = MacB.ToString(), Address = "192.0.2.12", GrantedAt = now, ExpiresAt = now.AddHours(1) });
        var h = new Harness(data);
        Assert.Equal([MacB, MacA], h.Vm.Cards.Select(c => c.Mac));
        Assert.True(h.Card(MacA).IsOffline);
        Assert.Empty(h.Alerts);
    }

    [Fact]
    public async Task Errors_that_stop_a_running_server_are_alerted()
    {
        var h = await Running();
        h.Control.Fail(ErrorCodes.OtherServerSeen, "192.0.2.254");
        Assert.Contains("192.0.2.254", Assert.Single(h.Alerts).Text);
        Assert.Null(h.Alerts[0].CopyText);
        h.Control.Set(SessionState.Stopped);
        h.Control.Fail(ErrorCodes.RestoreFailed, "x");
        Assert.Single(h.Alerts);
    }

    [Fact]
    public async Task Link_up_clears_the_link_down_message_and_restore_pending_offers_restore()
    {
        var h = await Running();
        h.Control.Tell(NoticeCodes.LinkDown, "Ethernet");
        Assert.Single(h.Vm.Messages);
        h.Control.Tell(NoticeCodes.LinkUp, "Ethernet");
        Assert.DoesNotContain(h.Vm.Messages, m => m.Code == NoticeCodes.LinkDown);
        h.Control.Set(SessionState.Faulted);
        Assert.True(h.Vm.CanRestore);
    }
}
