using SimpleDhcp.App.ViewModels;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Diagnostics;
using SimpleDhcp.Platform;
using static SimpleDhcp.App.Tests.Harness;

namespace SimpleDhcp.App.Tests;

/// <summary>출시 전 검토에서 나온 결함.</summary>
public class ReviewFixTests
{
    private const string Near = "192.168.100.50", Far = "192.168.0.50";
    private static readonly MacAddress MacC = new(0x020000000077);

    private static List<AdapterInfo> Two() => [FakeAdapters.Make("eth", "Ethernet"), FakeAdapters.Make("usb", "USB LAN")];

    private static async Task<Harness> Running(string language = "en")
    {
        var h = new Harness(language: language);
        await h.StartAsync();
        return h;
    }

    private static async Task<Harness> Both()
    {
        var h = new Harness(before: x => x.Adapters.List = Two());
        await h.Vm.RefreshAdaptersAsync();
        Row(h, "usb").IsChecked = true;
        await h.Vm.StartAsync();
        return h;
    }

    private static AdapterItem Row(Harness h, string id) => h.Vm.Adapters.Single(a => a.Id == id);

    // ---- 끝내지 못한 찾기 ----

    [Theory]
    [InlineData("en", "did not finish", "No new device")]
    [InlineData("ko", "끝내지 못했습니다", "새로 찾은 장비가 없습니다")]
    public async Task A_search_that_fails_without_a_reason_is_reported_as_unfinished(string language, string expected, string not)
    {
        var h = await Running(language);
        h.Control.OnFind.Enqueue((_, _) => Task.FromResult(false));
        await h.Vm.FindAsync();
        Assert.Contains(expected, h.Vm.FindStatusText);
        Assert.DoesNotContain(not, h.Vm.FindStatusText);
        Assert.DoesNotContain("Ethernet", h.Vm.FindStatusText);
    }

    [Fact]
    public async Task An_unfinished_search_still_counts_what_it_found()
    {
        var h = await Running();
        h.Control.OnFind.Enqueue((id, _) =>
        {
            h.Control.Hear(id, MacA, Far);
            return Task.FromResult(false);
        });
        await h.Vm.FindAsync();
        Assert.StartsWith("New devices found: 1.", h.Vm.FindStatusText);
        Assert.Contains("did not finish", h.Vm.FindStatusText);
    }

    [Fact]
    public async Task Only_the_unfinished_adapter_is_named()
    {
        var h = await Both();
        h.Control.OnFind.Enqueue((_, _) => Task.FromResult(true));
        h.Control.OnFind.Enqueue((_, _) => Task.FromResult(false));
        await h.Vm.FindAsync();
        Assert.StartsWith("USB LAN: ", h.Vm.FindStatusText);
        Assert.Contains("did not finish", h.Vm.FindStatusText);
        Assert.DoesNotContain("Ethernet", h.Vm.FindStatusText);
    }

    [Fact]
    public async Task A_failure_with_a_reason_is_not_also_called_unfinished()
    {
        var h = await Running();
        h.Control.OnFind.Enqueue((id, _) =>
        {
            h.Control.FailOn(id, ErrorCodes.NoLink, "Ethernet");
            return Task.FromResult(false);
        });
        await h.Vm.FindAsync();
        Assert.DoesNotContain("did not finish", h.Vm.FindStatusText);
    }

    // ---- 훑기가 다시 알린 장비 ----

    [Fact]
    public async Task A_device_reported_again_by_a_search_only_updates_when_it_was_last_seen()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Near);
        h.Control.Hear("eth", MacA, "192.168.100.60");
        h.Control.Hear("eth", MacB, Far);
        await h.ScanAfter(2, Ssh);
        h.Advance(3);
        var card = h.Card(MacA);
        var (alerts, sounds, order, scans) = (h.Alerts.Count, h.Sound.Played, h.Vm.Cards.ToList(), h.Scan.Calls.Count);
        h.Control.OnFind.Enqueue((id, _) =>
        {
            // 대표 IP가 아닌 것과 뒤에 있는 카드의 것
            h.Control.Hear(id, MacA, Near);
            return Task.FromResult(true);
        });
        await h.Vm.FindAsync();
        var at = h.Time.GetUtcNow();
        h.Advance(2);
        Assert.Equal(scans, h.Scan.Calls.Count);
        Assert.Equal(alerts, h.Alerts.Count);
        Assert.Equal(sounds, h.Sound.Played);
        Assert.Equal(order, h.Vm.Cards);
        Assert.Equal("192.168.100.60", card.IpText);
        Assert.Equal([22], h.Ports(MacA));
        Assert.Equal(at, card.GrantedAt);
        Assert.False(card.IsOffline);
        Assert.Contains("already found: 2", h.Vm.FindStatusText);
    }

    [Fact]
    public async Task A_forgotten_device_found_by_a_search_is_new_again()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Far);
        h.Vm.Forget(h.Card(MacA));
        h.Advance(5);
        h.Control.OnFind.Enqueue((id, _) =>
        {
            h.Control.Hear(id, MacA, Far);
            return Task.FromResult(true);
        });
        await h.Vm.FindAsync();
        Assert.True(h.Card(MacA).IsStatic);
        Assert.Equal(2, h.Alerts.Count);
        Assert.StartsWith("New devices found: 1.", h.Vm.FindStatusText);
    }

    [Fact]
    public async Task A_dhcp_card_heard_with_a_static_ip_is_changed_and_announced()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Far);
        h.Grant(MacA, "192.168.100.100");
        var alerts = h.Alerts.Count;
        h.Control.Hear("eth", MacA, Far);
        Assert.True(h.Card(MacA).IsStatic);
        Assert.Equal(Far, h.Card(MacA).IpText);
        Assert.Equal(alerts + 1, h.Alerts.Count);
    }

    // ---- 설정 창을 열어 둔 사이의 예약 ----

    private static async Task<SettingsViewModel> OpenSettings(Harness h, params (MacAddress Mac, string Ip)[] saved)
    {
        await h.StartAsync();
        foreach (var (mac, ip) in saved) h.Data.Reservations[mac.ToString()] = ip;
        return new SettingsViewModel(h.Vm);
    }

    private static ReservationRow Entry(SettingsViewModel s, MacAddress mac) => s.Reservations.Single(r => r.Mac == mac.ToString());

    [Fact]
    public async Task A_reservation_made_on_the_card_survives_saving_the_settings()
    {
        var h = new Harness();
        var s = await OpenSettings(h);
        h.Grant(MacA, "192.168.100.100");
        await h.Vm.ToggleReservationAsync(h.Card(MacA));
        s.NotifySound = false;
        Assert.True(s.Save());
        Assert.Equal("192.168.100.100", h.Data.Reservations[MacA.ToString()]);
        await Until(() => h.Control.Reservations.Count >= 2);
        Assert.True(h.Control.Reservations[^1].ContainsKey(MacA));
        // 창이 열린 채라 저장한 뒤의 목록을 보여 주고, 다시 저장해도 같다
        Assert.Equal("192.168.100.100", Entry(s, MacA).Address);
        Assert.True(s.Save());
        Assert.Single(h.Data.Reservations);
    }

    [Fact]
    public async Task A_reservation_removed_on_the_card_stays_removed()
    {
        var h = new Harness();
        var s = await OpenSettings(h, (MacA, "192.168.100.100"));
        h.Grant(MacA, "192.168.100.100");
        await h.Vm.ToggleReservationAsync(h.Card(MacA));
        Assert.True(s.Save());
        Assert.Empty(h.Data.Reservations);
        Assert.Empty(s.Reservations);
        Assert.True(s.Save());
        Assert.Empty(h.Data.Reservations);
    }

    [Fact]
    public async Task The_window_wins_for_the_rows_it_changed()
    {
        var h = new Harness();
        var s = await OpenSettings(h, (MacA, "192.168.100.10"), (MacB, "192.168.100.11"));
        // 카드 쪽이 A와 B를 바꾼다
        h.Data.Reservations[MacA.ToString()] = "192.168.100.20";
        h.Data.Reservations[MacB.ToString()] = "192.168.100.21";
        Entry(s, MacA).Address = "192.168.100.30";
        s.RemoveReservation(Entry(s, MacB));
        s.AddReservation();
        s.Reservations[^1].Mac = MacC.ToString();
        s.Reservations[^1].Address = "192.168.100.31";
        Assert.True(s.Save());
        Assert.Equal("192.168.100.30", h.Data.Reservations[MacA.ToString()]);
        Assert.False(h.Data.Reservations.ContainsKey(MacB.ToString()));
        Assert.Equal("192.168.100.31", h.Data.Reservations[MacC.ToString()]);
    }

    [Fact]
    public async Task A_conflict_after_merging_is_refused_with_the_reason()
    {
        var h = new Harness();
        var s = await OpenSettings(h);
        h.Data.Reservations[MacA.ToString()] = "192.168.100.10";
        s.AddReservation();
        s.Reservations[0].Mac = MacB.ToString();
        s.Reservations[0].Address = "192.168.100.10";
        s.LeaseMinutes = "30";
        Assert.False(s.Save());
        Assert.Contains("192.168.100.10", s.ReservationError);
        Assert.Contains(MacA.ToString(), s.ReservationError);
        Assert.Equal(60, h.Data.Settings.LeaseMinutes);
        Assert.False(h.Data.Reservations.ContainsKey(MacB.ToString()));
    }

    // ---- 문구와 알림 ----

    [Fact]
    public async Task The_confirmation_says_the_check_was_not_possible_without_a_link()
    {
        var h = new Harness(before: x => x.Adapters.List = [FakeAdapters.Make("eth", "Ethernet", up: false)]);
        h.Control.Reject(ErrorCodes.Unverified, "No link on the adapter");
        await h.StartAsync();
        Assert.Contains("no network link", Assert.Single(h.Confirms).Message);
        Assert.DoesNotContain("No link on the adapter", h.Confirms[0].Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_copy_is_not_called_copied(bool noClipboard)
    {
        var h = await Running();
        h.Vm.SetClipboard = noClipboard ? null : _ => throw new InvalidOperationException("busy");
        h.Grant(MacA, "192.168.100.100");
        await h.Vm.CopyIpAsync(h.Card(MacA));
        Assert.Equal("Could not copy", h.Card(MacA).CopiedText);
    }

    [Fact]
    public async Task A_terminal_failure_does_not_claim_a_copy_that_failed()
    {
        var terminal = new FakeTerminal { Result = Services.TerminalError.LaunchFailed };
        var h = new Harness(terminal: terminal);
        await h.StartAsync();
        h.Vm.SetClipboard = _ => throw new InvalidOperationException("busy");
        h.Grant(MacA, "192.168.100.100");
        await h.ScanAfter(2, Ssh);
        await h.Vm.UseServiceAsync(h.Card(MacA), h.Card(MacA).Services[0]);
        Assert.DoesNotContain(h.Vm.Messages, m => m.Text.Contains("was copied"));
        Assert.Equal("Could not copy", h.Card(MacA).CopiedText);
    }

    [Fact]
    public async Task A_browser_that_does_not_open_from_a_chip_is_told_on_the_card()
    {
        var h = await Running();
        h.Vm.OpenUri = _ => Task.FromResult(false);
        h.Grant(MacA, "192.168.100.100");
        await h.ScanAfter(2, Http);
        await h.Vm.UseServiceAsync(h.Card(MacA), h.Card(MacA).Services[0]);
        Assert.Contains("Could not open the browser", h.Card(MacA).CopiedText);
        Assert.Equal("http://192.168.100.100/", Assert.Single(h.Copied));
    }

    [Fact]
    public async Task A_found_static_device_takes_down_the_no_request_line()
    {
        var h = await Both();
        h.Advance(31);
        h.Control.Hear("eth", MacA, Far);
        Assert.Equal("usb", Assert.Single(h.Vm.Advices, a => a.Kind == AdviceKind.NoRequest).AdapterId);
        h.Advance(31);
        Assert.Equal("usb", Assert.Single(h.Vm.Advices, a => a.Kind == AdviceKind.NoRequest).AdapterId);
    }

    [Fact]
    public async Task Restore_errors_say_to_stop_first()
    {
        var h = await Both();
        h.Control.FailOn("usb", ErrorCodes.RestoreFailed, "reason");
        Assert.Contains("Stop", Row(h, "usb").ErrorText);
    }

    // ---- 다시 시도, 트레이, 통신 오류, 목록 ----

    [Fact]
    public async Task A_failed_adapter_that_is_plugged_back_can_be_retried()
    {
        var h = new Harness(before: x => x.Adapters.List = Two());
        await h.Vm.RefreshAdaptersAsync();
        Row(h, "usb").IsChecked = true;
        h.Control.Accept();
        h.Control.Reject(ErrorCodes.StartFailed, "reason");
        await h.Vm.StartAsync();
        h.Adapters.List = [Two()[0]];
        await h.Vm.RefreshAdaptersAsync();
        Assert.DoesNotContain(h.Vm.Adapters, a => a.Id == "usb");
        h.Adapters.List = Two();
        await h.Vm.RefreshAdaptersAsync();
        Assert.True(Row(h, "usb").IsChecked);
        Assert.True(Row(h, "usb").CanRetry);
    }

    [Fact]
    public async Task Start_is_not_available_while_restore_is_offered()
    {
        var h = new Harness(before: x => x.Restore.Exists = true);
        await h.Vm.RefreshAdaptersAsync();
        var answer = new TaskCompletionSource<bool>();
        h.Vm.Confirm = _ => answer.Task;
        var offer = h.Vm.CheckRestoreAsync();
        Assert.False(h.Vm.CanStart);
        await h.Vm.StartAsync();
        Assert.Empty(h.Control.Starts);
        answer.SetResult(true);
        await offer;
        Assert.Equal(1, h.Control.Restores);
        Assert.True(h.Vm.CanStart);
    }

    [Fact]
    public async Task A_protocol_error_stops_the_queued_adapters()
    {
        var h = new Harness(before: x => x.Adapters.List = Two());
        await h.Vm.RefreshAdaptersAsync();
        Row(h, "usb").IsChecked = true;
        h.Control.OnStart.Enqueue(request =>
        {
            h.Control.FailOn(null, ErrorCodes.ProtocolError);
            h.Control.Set(request.AdapterId, SessionState.Stopped);
            return Task.FromResult(false);
        });
        await h.Vm.StartAsync();
        Assert.Single(h.Control.Starts);
    }

    [Fact]
    public async Task A_slow_older_adapter_list_does_not_replace_a_newer_one()
    {
        var h = new Harness();
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var calls = 0;
        h.Adapters.Get = () =>
        {
            if (Interlocked.Increment(ref calls) > 1) return Two();
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return [FakeAdapters.Make("eth", "Ethernet")];
        };
        var older = h.Vm.RefreshAdaptersAsync();
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        await h.Vm.RefreshAdaptersAsync();
        release.Set();
        await older;
        Assert.Equal(2, h.Vm.Adapters.Count);
    }

    // ---- 서비스 확인 ----

    [Fact]
    public async Task A_stop_that_overtakes_the_scan_start_does_not_leave_the_card_checking()
    {
        var queue = new Queue<Action>();
        var h = new Harness(post: a =>
        {
            // 서비스 확인이 화면에 보내는 것만 붙잡아 순서를 바꾼다
            if (!a.Method.Name.Contains("AutoScanAsync")) a();
            else lock (queue) queue.Enqueue(a);
        });
        await h.StartAsync();
        h.Grant(MacA, "192.168.100.100");
        int Count() { lock (queue) return queue.Count; }
        Action Take() { lock (queue) return queue.Dequeue(); }
        h.Advance(2);
        await Until(() => Count() == 1);
        Take()();
        await Until(() => Count() == 1);
        var scanning = Take();
        await h.Control.StopAsync();
        scanning();
        await Until(() => h.Vm.PendingScans == 0);
        Assert.Equal("", h.Card(MacA).ScanText);
    }

    [Fact]
    public async Task A_static_device_whose_check_was_discarded_is_checked_when_the_link_returns()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Near);
        h.Advance(2);
        await Until(() => h.Scan.Calls.Count == 1);
        h.Control.TellOn("eth", NoticeCodes.LinkDown);
        h.Scan.Calls[0].Finish();
        await Until(() => h.Vm.PendingScans == 0);
        // 남은 일정도 끝난 뒤에 링크가 돌아온다. 지나간 시각들은 두 번으로 합쳐진다
        h.Advance(100);
        for (var count = 2; count <= 3; count++)
        {
            await Until(() => h.Scan.Calls.Count == count);
            h.Scan.Calls[^1].Finish();
        }
        await Until(() => h.Vm.PendingScans == 0);
        h.Control.TellOn("eth", NoticeCodes.LinkUp);
        await h.ScanAfter(2, Ssh);
        Assert.Equal([22], h.Ports(MacA));
    }
}
