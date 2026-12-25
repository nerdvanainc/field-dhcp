using System.Net;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SimpleDhcp.App.ViewModels;
using SimpleDhcp.App.Views;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Export;
using SimpleDhcp.Core.Storage;
using SimpleDhcp.Platform;
using static SimpleDhcp.App.Tests.Harness;

namespace SimpleDhcp.App.Tests;

/// <summary>고정 IP 장비 찾기 화면(작업 5B). eth의 서버는 192.168.100.1/24다.</summary>
public class StaticUiTests
{
    private const string Near = "192.168.100.50", Far = "192.168.0.50", Far2 = "192.168.0.60";
    private static readonly MacAddress MacC = new(0x020000000077);

    private static List<AdapterInfo> Two() => [FakeAdapters.Make("eth", "Ethernet"), FakeAdapters.Make("usb", "USB LAN")];

    private static async Task<Harness> Running()
    {
        var h = new Harness();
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
    private static IPAddress Ip(string text) => IPAddress.Parse(text);

    // ---- 카드 ----

    [Fact]
    public async Task A_heard_device_gets_a_static_card_and_an_alert_but_is_not_stored()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Far);
        var card = h.Card(MacA);
        Assert.True(card.IsStatic);
        Assert.Equal(Far, card.IpText);
        Assert.Equal("eth", card.AdapterId);
        Assert.False(card.IsOffline);
        Assert.StartsWith("Found ", card.GrantedText);
        var alert = Assert.Single(h.Alerts);
        Assert.Contains(Far, alert.Text);
        Assert.Equal(Far, alert.CopyText);
        Assert.Equal(1, h.Sound.Played);
        Assert.Empty(h.Data.Leases);
        h.Advance(20);
        Assert.False(card.IsOffline);
    }

    [Fact]
    public async Task One_card_per_mac_shows_the_latest_ip_and_lists_the_others()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Far);
        h.Control.Hear("eth", MacA, "10.0.0.9");
        var card = Assert.Single(h.Vm.Cards.OfType<DeviceCardViewModel>());
        Assert.Equal("10.0.0.9", card.IpText);
        Assert.True(card.HasOtherAddresses);
        Assert.Equal("Other IPs: " + Far, card.OtherAddressesText);
    }

    [Fact]
    public async Task The_saved_alias_is_used_by_mac()
    {
        var data = new AppData();
        data.Aliases[MacA.ToString()] = "bench";
        var h = new Harness(data);
        await h.StartAsync();
        h.Control.Hear("eth", MacA, Far);
        Assert.Equal("bench", h.Card(MacA).Alias);
        Assert.Equal("bench", h.Alerts[0].Title);
    }

    [Fact]
    public async Task A_dhcp_grant_turns_it_into_a_dhcp_card()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Far);
        h.Grant(MacA, "192.168.100.100");
        var card = Assert.Single(h.Vm.Cards.OfType<DeviceCardViewModel>());
        Assert.False(card.IsStatic);
        Assert.False(card.ShowConnect);
        Assert.False(card.HasOtherAddresses);
        Assert.Equal("192.168.100.100", card.IpText);
        Assert.Equal(DeviceKind.Dhcp, Assert.Single(h.Vm.ExportRows()).Kind);
    }

    [Fact]
    public async Task A_late_release_or_decline_does_not_change_a_static_card()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Far);
        h.Control.Lease(LeaseEventKind.Released, h.MakeLease(MacA, "192.168.100.100", minutes: 0));
        h.Control.Lease(LeaseEventKind.Declined, h.MakeLease(MacA, "192.168.100.100"));
        Assert.True(h.Card(MacA).IsStatic);
        Assert.Equal(Far, h.Card(MacA).IpText);
    }

    [Fact]
    public async Task An_old_dhcp_record_heard_with_a_static_ip_becomes_a_static_card()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        h.Control.Hear("eth", MacA, Far);
        var card = Assert.Single(h.Vm.Cards.OfType<DeviceCardViewModel>());
        Assert.True(card.IsStatic);
        Assert.Equal(Far, card.IpText);
    }

    [Fact]
    public async Task The_csv_marks_it_static()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Far);
        var row = Assert.Single(h.Vm.ExportRows());
        Assert.Equal(DeviceKind.Static, row.Kind);
        Assert.Equal(Far, row.Address);
        Assert.Equal(h.Time.GetUtcNow(), row.FirstSeen);
        Assert.True(h.Vm.CanExport);
    }

    // ---- 접속과 [연결] ----

    [Fact]
    public async Task A_device_in_the_pc_subnet_is_used_without_connecting()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Near);
        Assert.False(h.Card(MacA).ShowConnect);
        Assert.True(h.Card(MacA).CanScan);
        await h.ScanAfter(2, Ssh);
        Assert.Equal([22], h.Ports(MacA));
        Assert.True(h.Vm.IsConnectedStaticDevice("eth", Ip(Near)));
    }

    [Fact]
    public async Task Another_subnet_needs_connect_and_is_not_scanned_before_it()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Far);
        var card = h.Card(MacA);
        Assert.True(card.ShowConnect);
        Assert.True(card.CanConnect);
        Assert.False(card.CanScan);
        h.Advance(100);
        Assert.Empty(h.Scan.Calls);
        Assert.False(h.Vm.IsConnectedStaticDevice("eth", Ip(Far)));
    }

    [Fact]
    public async Task Connect_adds_the_pc_address_and_then_the_card_works_like_a_dhcp_card()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Far);
        h.Control.Hear("eth", MacB, Far2);
        var card = h.Card(MacA);
        await h.Vm.ConnectAsync(card);
        Assert.Equal(("eth", Ip(Far), 24), Assert.Single(h.Control.Connects));
        Assert.False(card.ShowConnect);
        Assert.False(card.IsConnecting);
        Assert.Equal("Address added to this PC: 192.168.0.250/24", card.PcAddressText);
        Assert.True(card.CanStartFullScan);
        Assert.True(h.Vm.IsConnectedStaticDevice("eth", Ip(Far)));
        Assert.False(h.Vm.IsConnectedStaticDevice("usb", Ip(Far)));
        // 같은 대역의 다른 장비는 [연결] 없이 쓴다
        Assert.False(h.Card(MacB).ShowConnect);
        Assert.True(h.Card(MacB).HasPcAddress);
        h.Advance(2);
        await Until(() => h.Scan.Calls.Count == 2);
        foreach (var call in h.Scan.Calls) call.Finish(Http);
        await Until(() => h.Vm.PendingScans == 0);
        Assert.Equal([80], h.Ports(MacA));
        await h.Vm.UseServiceAsync(card, card.Services[0]);
        Assert.Equal("http://192.168.0.50/", Assert.Single(h.Opened).ToString());
    }

    [Theory]
    [InlineData("16", true)]
    [InlineData("30", true)]
    [InlineData("15", false)]
    [InlineData("31", false)]
    [InlineData("", false)]
    public async Task The_prefix_must_be_16_to_30(string prefix, bool accepted)
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Far);
        h.Card(MacA).ConnectPrefix = prefix;
        await h.Vm.ConnectAsync(h.Card(MacA));
        Assert.Equal(accepted ? 1 : 0, h.Control.Connects.Count);
        Assert.Equal(!accepted, h.Card(MacA).HasConnectError);
    }

    [Fact]
    public async Task A_connect_failure_is_shown_on_the_card_only()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Far);
        h.Control.OnConnect.Enqueue((id, _, _) =>
        {
            h.Control.FailOn(id, ErrorCodes.ConnectOverlap, "Wi-Fi", "192.168.0.0/24");
            return Task.FromResult(false);
        });
        var alerts = h.Alerts.Count;
        await h.Vm.ConnectAsync(h.Card(MacA));
        var card = h.Card(MacA);
        Assert.Contains("Wi-Fi", card.ConnectError);
        Assert.True(card.CanConnect);
        Assert.False(Row(h, "eth").HasError);
        Assert.DoesNotContain(h.Vm.Messages, m => m.Code == ErrorCodes.ConnectOverlap);
        Assert.Equal(alerts, h.Alerts.Count);
        // 다시 눌러 성공하면 이유가 지워진다
        await h.Vm.ConnectAsync(card);
        Assert.False(card.HasConnectError);
    }

    [Fact]
    public async Task Stopping_clears_the_connection_and_a_restart_finds_it_again()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Far);
        await h.Vm.ConnectAsync(h.Card(MacA));
        await h.Vm.StopAsync();
        var card = h.Card(MacA);
        Assert.False(card.HasPcAddress);
        Assert.False(card.ShowConnect);
        Assert.False(card.CanScan);
        Assert.False(h.Vm.IsConnectedStaticDevice("eth", Ip(Far)));
        Assert.DoesNotContain(h.Vm.Messages, m => m.Code == NoticeCodes.StaticAddressAdded);

        await h.Vm.StartAsync();
        Assert.True(card.ShowConnect);
        h.Control.Hear("eth", MacA, Far);
        Assert.Equal(2, h.Alerts.Count);
        Assert.Single(h.Vm.Cards);
    }

    // ---- 스캔의 소유 어댑터 ----

    [Fact]
    public async Task A_result_is_discarded_when_the_link_of_a_connected_device_is_down()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Far);
        await h.Vm.ConnectAsync(h.Card(MacA));
        h.Advance(2);
        await Until(() => h.Scan.Calls.Count == 1);
        h.Control.TellOn("eth", NoticeCodes.LinkDown);
        h.Scan.Calls[0].Finish();
        await Until(() => h.Vm.PendingScans == 0);
        Assert.Equal("Link down; result discarded", h.Card(MacA).ScanText);
    }

    [Fact]
    public async Task Stopping_its_adapter_cancels_the_scan_and_another_adapter_does_not_take_over()
    {
        var h = await Both();
        // usb의 대역(192.168.101.0/24) 주소지만 eth에서 들었다
        h.Control.Hear("eth", MacA, "192.168.101.50");
        var card = h.Card(MacA);
        Assert.True(card.ShowConnect);
        await h.Vm.ConnectAsync(card);
        h.Advance(2);
        await Until(() => h.Scan.Calls.Count == 1);
        await h.Control.StopAsync("eth");
        Assert.True(h.Scan.Calls[0].Cancel.IsCancellationRequested);
        Assert.False(card.CanScan);
        Assert.False(card.HasPcAddress);
    }

    [Fact]
    public async Task A_device_moved_to_another_adapter_drops_the_old_connection()
    {
        var h = await Both();
        h.Control.Hear("eth", MacA, Far);
        await h.Vm.ConnectAsync(h.Card(MacA));
        await h.ScanAfter(2, Ssh);
        h.Control.Hear("usb", MacA, Far);
        var card = h.Card(MacA);
        Assert.Equal("usb", card.AdapterId);
        Assert.Empty(card.Services);
        Assert.True(card.ShowConnect);
        Assert.False(card.HasPcAddress);
        await h.Vm.ConnectAsync(card);
        Assert.Equal("usb", h.Control.Connects[^1].Id);
        Assert.True(card.CanScan);
        Assert.True(h.Vm.IsConnectedStaticDevice("usb", Ip(Far)));
    }

    // ---- 훑기 ----

    [Fact]
    public async Task The_button_searches_every_running_adapter_one_at_a_time_with_the_saved_subnets()
    {
        var h = await Both();
        h.Data.Settings.StaticSubnets = ["192.168.7.0/24", "10.1.1.0/24"];
        Assert.True(h.Vm.ShowFindBar);
        Assert.True(h.Vm.CanFind);
        var first = new TaskCompletionSource<bool>();
        h.Control.OnFind.Enqueue((id, _) =>
        {
            h.Control.Progress(id, 1, 2, "192.168.7.0/24");
            return first.Task;
        });
        var find = h.Vm.FindAsync();
        await Until(() => h.Vm.FindStatusText.Contains("192.168.7.0/24"));
        Assert.Equal("Ethernet: Scanning 192.168.7.0/24 (1/2)", h.Vm.FindStatusText);
        Assert.True(h.Vm.IsFinding);
        Assert.False(h.Vm.CanFind);
        Assert.Single(h.Control.Finds);
        first.SetResult(true);
        await find;
        Assert.Equal(["eth", "usb"], h.Control.Finds.Select(f => f.Id));
        Assert.Equal(["192.168.7.0/24", "10.1.1.0/24"], h.Control.Finds[1].Subnets);
        Assert.False(h.Vm.IsFinding);
        Assert.Contains("turning the device off and on", h.Vm.FindStatusText);
    }

    [Fact]
    public async Task The_result_counts_new_devices_and_lists_skipped_subnets()
    {
        var h = await Running();
        h.Control.OnFind.Enqueue((id, _) =>
        {
            h.Control.Hear(id, MacA, Far);
            h.Control.TellOn(id, NoticeCodes.FindSkippedOverlap, "10.0.0.0/24", "Wi-Fi");
            h.Control.TellOn(id, NoticeCodes.FindSkippedFailed, "10.0.1.0/24", "No free address");
            h.Control.TellOn(id, NoticeCodes.FindAnswersAll, "10.0.2.0/24", "02:00:00:00:00:99");
            return Task.FromResult(true);
        });
        await h.Vm.FindAsync();
        Assert.StartsWith("New devices found: 1.", h.Vm.FindStatusText);
        Assert.Contains("10.0.0.0/24", h.Vm.FindStatusText);
        Assert.Contains("10.0.1.0/24", h.Vm.FindStatusText);
        Assert.Contains("No free address", h.Vm.FindStatusText);
        Assert.Contains("10.0.2.0/24", h.Vm.FindStatusText);
        Assert.Contains("02:00:00:00:00:99", h.Vm.FindStatusText);
        Assert.DoesNotContain(h.Vm.Messages, m => m.Code.StartsWith("find-"));

        await h.Vm.FindAsync();
        Assert.Contains("already found: 1", h.Vm.FindStatusText);
        h.Vm.DismissFindResult();
        Assert.Equal("", h.Vm.FindStatusText);
    }

    [Fact]
    public async Task A_search_failure_is_shown_with_the_result()
    {
        var h = await Running();
        h.Control.OnFind.Enqueue((id, _) =>
        {
            h.Control.FailOn(id, ErrorCodes.FindFailed, "Access is denied.");
            return Task.FromResult(false);
        });
        await h.Vm.FindAsync();
        Assert.Contains("Access is denied.", h.Vm.FindStatusText);
        Assert.False(Row(h, "eth").HasError);
    }

    [Fact]
    public async Task Cancel_stops_the_search_and_the_next_adapter_is_not_searched()
    {
        var h = await Both();
        h.Control.OnFind.Enqueue(async (_, cancel) =>
        {
            var done = new TaskCompletionSource<bool>();
            using var registration = cancel.Register(() => done.TrySetResult(false));
            return await done.Task;
        });
        var find = h.Vm.FindAsync();
        await Until(() => h.Control.Finds.Count == 1);
        h.Vm.CancelFind();
        await find;
        Assert.Single(h.Control.Finds);
        Assert.Equal("Search cancelled.", h.Vm.FindStatusText.Split('\n')[0]);
    }

    [Fact]
    public async Task Stopping_cancels_the_search_and_hides_the_bar()
    {
        var h = await Both();
        h.Control.OnFind.Enqueue(async (_, cancel) =>
        {
            var done = new TaskCompletionSource<bool>();
            using var registration = cancel.Register(() => done.TrySetResult(false));
            return await done.Task;
        });
        var find = h.Vm.FindAsync();
        await Until(() => h.Control.Finds.Count == 1);
        await h.Vm.StopAsync();
        await find;
        Assert.Single(h.Control.Finds);
        Assert.True(h.Control.Finds[0].Cancel.IsCancellationRequested);
        Assert.False(h.Vm.ShowFindBar);
        Assert.Equal("", h.Vm.FindStatusText);
    }

    [Fact]
    public async Task Many_devices_from_one_search_make_one_alert()
    {
        var h = await Running();
        h.Control.OnFind.Enqueue((id, _) =>
        {
            for (var i = 1; i <= 6; i++) h.Control.Hear(id, new MacAddress(0x020000000100 + (ulong)i), $"192.168.0.{i}");
            return Task.FromResult(true);
        });
        await h.Vm.FindAsync();
        Assert.Equal("6 static IP devices found", Assert.Single(h.Alerts).Title);
        Assert.Equal(1, h.Sound.Played);
    }

    [Fact]
    public async Task A_few_devices_are_announced_at_the_end_of_each_subnet()
    {
        var h = await Running();
        var alerts = new List<int>();
        h.Control.OnFind.Enqueue((id, _) =>
        {
            h.Control.Progress(id, 1, 2, "192.168.0.0/24");
            h.Control.Hear(id, MacA, Far);
            alerts.Add(h.Alerts.Count);
            h.Control.Progress(id, 2, 2, "10.0.0.0/24");
            alerts.Add(h.Alerts.Count);
            h.Control.Hear(id, MacB, "10.0.0.5");
            return Task.FromResult(true);
        });
        await h.Vm.FindAsync();
        Assert.Equal([0, 1], alerts);
        Assert.Equal(2, h.Alerts.Count);
        Assert.Equal("Static IP device found · 10.0.0.5", h.Alerts[1].Text);
    }

    [Fact]
    public async Task The_advice_line_button_searches_only_its_adapter()
    {
        var h = await Both();
        h.Advance(31);
        var advices = h.Vm.Advices.Where(a => a.Kind == Core.Diagnostics.AdviceKind.NoRequest).ToList();
        Assert.Equal(2, advices.Count);
        Assert.All(advices, a => Assert.True(a.ShowFind));
        await h.Vm.FindAsync(advices[1].AdapterId);
        Assert.Equal("usb", Assert.Single(h.Control.Finds).Id);
    }

    [Theory]
    [InlineData(AddressOrigin.Dhcp, false, false)]
    [InlineData(AddressOrigin.Dhcp, false, true)]
    [InlineData(AddressOrigin.LinkLocal, true, true)]
    public async Task A_connected_network_is_confirmed_before_searching(AddressOrigin origin, bool gateway, bool agree)
    {
        var h = new Harness(before: x => x.Adapters.List =
            [FakeAdapters.Make("eth", "Ethernet", origin: origin, address: "192.0.2.20", prefix: 24, gateway: gateway)]);
        await h.StartAsync();
        h.Confirms.Clear();
        h.Answers.Clear();
        h.Answers.Enqueue(agree);
        await h.Vm.FindAsync();
        Assert.Contains("Ethernet", Assert.Single(h.Confirms).Message);
        Assert.Equal(agree ? 1 : 0, h.Control.Finds.Count);
        Assert.False(h.Vm.IsFinding);
    }

    [Fact]
    public async Task A_direct_link_is_searched_without_asking()
    {
        var h = await Running();
        await h.Vm.FindAsync();
        Assert.Empty(h.Confirms);
        Assert.Single(h.Control.Finds);
    }

    // ---- 임시 IP가 어댑터의 대표 주소로 보일 때 ----

    private static void Show(Harness h, AddressOrigin origin, string address, int prefix = 24)
    {
        h.Adapters.List = [FakeAdapters.Make("eth", "Ethernet", origin: origin, address: address, prefix: prefix)];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_temporary_address_does_not_change_the_pc_ip_or_the_saved_settings(bool connect)
    {
        var h = await Running();
        var temporary = "192.168.0.250";
        if (connect)
        {
            h.Control.Hear("eth", MacA, Far);
            await h.Vm.ConnectAsync(h.Card(MacA));
        }
        else await h.Vm.FindAsync();

        Show(h, AddressOrigin.Static, temporary);
        await h.Vm.RefreshAdaptersAsync();
        Assert.Equal("192.168.100.1", h.Vm.AddressText);
        Assert.False(h.Vm.AddressLocked);
        Assert.Equal("", Row(h, "eth").DetailText);

        // 중지 직후에도 목록이 아직 바뀌지 않았다
        await h.Vm.StopAsync();
        await h.Vm.RefreshAdaptersAsync();
        Assert.Equal("192.168.100.1", h.Vm.AddressText);
        Assert.False(h.Vm.AddressLocked);
        Assert.True(h.Vm.CanEditAddress);

        await h.Vm.StartAsync();
        Assert.Equal("192.168.100.1", h.Control.Starts[^1].Config.ServerAddress.ToString());
        Assert.Equal("192.168.100.1", h.Data.Settings.ServerAddress);
    }

    [Fact]
    public async Task A_temporary_address_does_not_count_in_the_overlap_check()
    {
        var h = await Both();
        h.Control.Hear("eth", MacA, "192.168.101.50");
        await h.Vm.ConnectAsync(h.Card(MacA));
        await h.Control.StopAsync("usb");
        h.Adapters.List = [FakeAdapters.Make("eth", "Ethernet", origin: AddressOrigin.Static, address: "192.168.101.250", prefix: 24),
            FakeAdapters.Make("usb", "USB LAN")];
        await h.Vm.RefreshAdaptersAsync();
        await h.Vm.RetryAsync(Row(h, "usb"));
        Assert.Empty(Row(h, "usb").ErrorText);
        await h.Vm.StopAsync();
        await h.Vm.StartAsync();
        Assert.Equal("192.168.101.1", h.Control.Starts[^1].Config.ServerAddress.ToString());
    }

    [AvaloniaFact]
    public async Task Long_after_the_stop_the_adapter_list_is_trusted_again()
    {
        // 중지 때 스스로 하는 목록 새로 고침과 겹치지 않게 앱처럼 화면 스레드로 옮긴다
        var h = new Harness(post: a => Dispatcher.UIThread.Post(a));
        await h.StartAsync();
        await Until(() => h.Vm.IsRunning);
        await h.Vm.FindAsync();
        await h.Vm.StopAsync();
        await Until(() => !h.Vm.IsRunning);
        h.Advance(60);
        Show(h, AddressOrigin.Static, "192.168.0.10");
        await h.Vm.RefreshAdaptersAsync();
        Assert.Equal("192.168.0.10", h.Vm.AddressText);
        Assert.True(h.Vm.AddressLocked);
    }

    [Theory]
    [InlineData(SessionState.Stopping, AddressOrigin.LinkLocal, false)]
    [InlineData(SessionState.Faulted, AddressOrigin.LinkLocal, false)]
    [InlineData(SessionState.Stopping, AddressOrigin.Static, true)]
    [InlineData(SessionState.Faulted, AddressOrigin.Static, true)]
    public async Task Only_an_address_from_before_the_start_is_called_static(SessionState state, AddressOrigin origin, bool hint)
    {
        var h = new Harness();
        Show(h, origin, origin == AddressOrigin.Static ? "192.168.100.1" : "169.254.1.5");
        await h.StartAsync();
        // 서버가 넣은 주소도 OS에는 고정 IP로 보인다
        Show(h, AddressOrigin.Static, "192.168.100.1");
        await h.Vm.RefreshAdaptersAsync();
        h.Control.Set("eth", state);
        Assert.Equal(hint ? h.Vm.L.StaticHint : "", h.Vm.SubText);
    }

    // ---- 오류 ----

    [Theory]
    [InlineData(ErrorCodes.ListenFailed, "Cannot listen")]
    [InlineData(ErrorCodes.TemporaryRemoveFailed, "removed again when the server stops")]
    public async Task Side_errors_are_on_the_row_without_failing_it(string code, string expected)
    {
        var h = await Running();
        if (code == ErrorCodes.ListenFailed) h.Control.FailOn("eth", code, "Not supported");
        else h.Control.FailOn("eth", code, "192.168.0.250", "Access is denied.");
        var row = Row(h, "eth");
        Assert.Contains(expected, row.ErrorText);
        Assert.Equal("Running", row.StatusText);
        Assert.False(row.IsFailed);
        Assert.False(row.CanRetry);
        Assert.NotEmpty(row.ErrorDetail);
        await h.Vm.StopAsync();
        Assert.False(row.HasError);
        Assert.False(row.CanRetry);
    }

    [Fact]
    public async Task A_removal_failure_while_stopping_does_not_leave_the_row_failed()
    {
        var h = await Running();
        h.Control.Set("eth", SessionState.Stopping);
        h.Control.FailOn("eth", ErrorCodes.TemporaryRemoveFailed, "192.168.0.250", "Access is denied.");
        h.Control.Set("eth", SessionState.Stopped);
        Assert.False(Row(h, "eth").HasError);
        Assert.Contains(h.Vm.Messages, m => m.Code == ErrorCodes.TemporaryRemoveFailed);
    }

    [Fact]
    public async Task A_device_found_again_after_a_restart_is_checked_again()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Near);
        await h.ScanAfter(2, Ssh);
        await h.Vm.StopAsync();
        await h.Vm.StartAsync();
        h.Control.Hear("eth", MacA, Near);
        await h.ScanAfter(2, Http);
        Assert.Contains(80, h.Ports(MacA));
    }

    [Fact]
    public async Task A_connect_reason_that_arrives_late_does_not_survive_a_restart()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Far);
        h.Control.OnConnect.Enqueue(async (id, _, _) =>
        {
            await h.Vm.StopAsync();
            h.Control.FailOn(id, ErrorCodes.StaticNotRunning);
            return false;
        });
        await h.Vm.ConnectAsync(h.Card(MacA));
        await h.Vm.StartAsync();
        Assert.True(h.Card(MacA).ShowConnect);
        Assert.False(h.Card(MacA).HasConnectError);
    }

    [Fact]
    public async Task An_alert_for_an_unnamed_device_says_it_is_new()
    {
        var h = await Running();
        h.Control.Hear("eth", MacA, Far);
        Assert.Equal("New device", h.Alerts[0].Title);
    }

    [Theory]
    [InlineData(ErrorCodes.ListenFailed, "reason", null, "reason")]
    [InlineData(ErrorCodes.FindFailed, "reason", null, "reason")]
    [InlineData(ErrorCodes.ConnectFailed, "reason", null, "reason")]
    [InlineData(ErrorCodes.TemporaryRemoveFailed, "192.168.0.250", "reason", "reason")]
    [InlineData(ErrorCodes.ConnectInvalid, "192.168.0.50", null, null)]
    public void Error_codes_keep_the_reason_on_the_detail_line(string code, string first, string? second, string? detail)
        => Assert.Equal(detail, CodeText.Error(code, second is null ? [first] : [first, second], "en").Detail);

    [Fact]
    public void A_skipped_subnet_keeps_its_reason()
        => Assert.Equal("reason", CodeText.Notice(NoticeCodes.FindSkippedFailed, ["10.0.0.0/24", "reason"], "en").Detail);

    // ---- 설정 ----

    [Fact]
    public async Task Subnets_are_edited_in_the_settings_window()
    {
        var h = await Running();
        var model = new SettingsViewModel(h.Vm);
        Assert.Equal("", model.Subnets);
        Assert.Contains("10 subnet(s), about 70 s", model.SubnetsTime);
        model.Subnets = "192.168.7.0/24, 10.1.1.0/24\n192.168.8.0/24";
        Assert.Contains("3 subnet(s), about 21 s", model.SubnetsTime);
        Assert.True(model.Save());
        Assert.Equal(["192.168.7.0/24", "10.1.1.0/24", "192.168.8.0/24"], h.Data.Settings.StaticSubnets);

        foreach (var bad in new[] { "192.168.7.5/24", "8.8.8.0/24", "192.168.7.0/16", "abc" })
        {
            model.Subnets = bad;
            Assert.False(model.Save());
            Assert.NotEmpty(model.SubnetsError);
        }
        Assert.Equal(3, h.Data.Settings.StaticSubnets.Count);

        model.Subnets = "  ";
        Assert.True(model.Save());
        Assert.Equal(Core.Arp.StaticSubnets.Default, h.Data.Settings.StaticSubnets);
        Assert.Empty(model.SubnetsError);
    }

    // ---- 화면 ----

    [AvaloniaFact]
    public async Task The_window_has_the_find_button_and_the_card_connect_button()
    {
        var h = new Harness();
        var window = new MainWindow(h.Vm);
        window.Show();
        await h.StartAsync();
        h.Advance(31);
        Dispatcher.UIThread.RunJobs();

        T Find<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);
        void Click(Button button)
        {
            Assert.True(button.IsEffectivelyVisible);
            Assert.True(button.IsEffectivelyEnabled);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }

        Click(Find<Button>("AdviceFindButton"));
        await Until(() => h.Control.Finds.Count == 1 && !h.Vm.IsFinding);
        h.Control.Hear("eth", MacA, Far);
        Dispatcher.UIThread.RunJobs();
        Assert.True(Find<Control>("StaticBadge").IsEffectivelyVisible);
        // 장비를 찾았으므로 요청이 없다는 줄은 내린다
        Assert.False(h.Vm.HasAdvice);
        Click(Find<Button>("FindButton"));
        await Until(() => h.Control.Finds.Count == 2 && !h.Vm.IsFinding);
        Click(Find<Button>("ConnectButton"));
        await Until(() => h.Control.Connects.Count == 1 && h.Card(MacA).HasPcAddress);
        Dispatcher.UIThread.RunJobs();
        Assert.False(Find<Button>("ConnectButton").IsEffectivelyVisible);
        window.CloseForExit();
    }
}
