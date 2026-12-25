using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SimpleDhcp.App.ViewModels;
using SimpleDhcp.App.Views;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Diagnostics;
using SimpleDhcp.Core.Storage;
using SimpleDhcp.Platform;
using static SimpleDhcp.App.Tests.Harness;

namespace SimpleDhcp.App.Tests;

public class MultiAdapterUiTests
{
    private static readonly MacAddress MacC = new(0x020000000077);

    private static List<AdapterInfo> Two() => [FakeAdapters.Make("eth", "Ethernet"), FakeAdapters.Make("usb", "USB LAN")];

    private static Harness Make(AppData? data = null, List<AdapterInfo>? adapters = null)
        => new(data, before: x => x.Adapters.List = adapters ?? Two());

    private static AdapterItem Row(Harness h, string id) => h.Vm.Adapters.Single(a => a.Id == id);

    private static async Task<Harness> Both(AppData? data = null)
    {
        var h = Make(data);
        await h.Vm.RefreshAdaptersAsync();
        Row(h, "usb").IsChecked = true;
        await h.Vm.StartAsync();
        return h;
    }

    private static string[] Checked(Harness h) => h.Vm.Adapters.Where(a => a.IsChecked).Select(a => a.Id).ToArray();

    // ---- 목록과 저장 ----

    [Fact]
    public async Task Only_one_adapter_is_checked_at_first_and_virtual_ones_are_folded()
    {
        var h = Make(adapters: [.. Two(), FakeAdapters.Make("v", "vEthernet", virt: true)]);
        await h.Vm.RefreshAdaptersAsync();
        Assert.Equal(["eth"], Checked(h));
        Assert.False(Row(h, "v").IsShown);
        Assert.True(h.Vm.HasVirtualToggle);
        h.Vm.ShowVirtual = true;
        Assert.True(Row(h, "v").IsShown);
        // 고른 가상 어댑터는 접어도 보인다
        Row(h, "v").IsChecked = true;
        h.Vm.ShowVirtual = false;
        Assert.True(Row(h, "v").IsShown);
    }

    [Fact]
    public async Task Only_checked_adapters_are_shown_while_running()
    {
        var h = Make(adapters: [.. Two(), FakeAdapters.Make("spare", "Spare")]);
        await h.Vm.RefreshAdaptersAsync();
        await h.Vm.StartAsync();
        Assert.Equal(["eth"], h.Vm.Adapters.Where(a => a.IsShown).Select(a => a.Id));
        Assert.False(Row(h, "eth").CanCheck);
        await h.Vm.StopAsync();
        Assert.Equal(3, h.Vm.Adapters.Count(a => a.IsShown));
    }

    [Fact]
    public async Task Nothing_checked_cannot_be_started()
    {
        var h = Make();
        await h.Vm.RefreshAdaptersAsync();
        Row(h, "eth").IsChecked = false;
        Assert.False(h.Vm.CanStart);
        h.Adapters.List.Add(FakeAdapters.Make("third", "Third"));
        await h.Vm.RefreshAdaptersAsync();
        Assert.Empty(Checked(h));
    }

    [Fact]
    public async Task Choice_and_per_adapter_addresses_are_saved_and_read_back()
    {
        var h = Make();
        await h.Vm.RefreshAdaptersAsync();
        Row(h, "usb").IsChecked = true;
        Row(h, "usb").AddressText = "192.0.2.1";
        await h.Vm.StartAsync();
        Assert.Equal(["eth", "usb"], h.Data.Settings.SelectedAdapters);
        Assert.Equal("192.0.2.1", h.Data.Settings.Find("usb")!.Address);
        Assert.True(h.Dirty > 0);

        var again = Make(h.Data);
        await again.Vm.RefreshAdaptersAsync();
        Assert.Equal(["eth", "usb"], Checked(again));
        Assert.Equal("192.0.2.1", Row(again, "usb").AddressText);
        Assert.Equal("192.168.100.1", Row(again, "eth").AddressText);
    }

    [Fact]
    public async Task A_missing_adapter_keeps_its_settings_and_returns_checked()
    {
        var data = new AppData();
        data.Settings.SelectedAdapters = ["usb"];
        data.Settings.Upsert(new AdapterSettings { Id = "usb", Address = "192.0.2.1", PrefixLength = 24 });
        var h = Make(data, [FakeAdapters.Make("eth", "Ethernet")]);
        await h.Vm.RefreshAdaptersAsync();
        // 저장된 것이 없으면 기본 선택으로 보이되 저장은 바꾸지 않는다
        Assert.Equal(["eth"], Checked(h));
        await h.Vm.StartAsync();
        await h.Vm.StopAsync();
        Assert.Equal("192.0.2.1", data.Settings.Find("usb")!.Address);

        data.Settings.SelectedAdapters = ["usb"];
        var later = Make(data);
        await later.Vm.RefreshAdaptersAsync();
        Assert.Equal(["usb"], Checked(later));
        Assert.Equal("192.0.2.1", Row(later, "usb").AddressText);
    }

    [Fact]
    public async Task Legacy_settings_move_to_the_adapter_they_named()
    {
        var data = new AppData();
        data.Settings.AdapterId = "usb";
        data.Settings.ServerAddress = "192.0.2.1";
        data.Settings.PoolFirst = "192.0.2.10";
        data.Settings.PoolLast = "192.0.2.20";
        var h = Make(data);
        await h.Vm.RefreshAdaptersAsync();
        Assert.Equal(["usb"], Checked(h));
        Assert.Equal("192.0.2.1", Row(h, "usb").AddressText);
        await h.Vm.StartAsync();
        Assert.Equal("192.0.2.10", Assert.Single(h.Control.Starts).Config.PoolFirst.ToString());
    }

    // ---- 대역 ----

    [Fact]
    public async Task Suggestions_do_not_overlap_each_other_or_other_pc_adapters()
    {
        var h = Make(adapters:
        [
            .. Two(),
            FakeAdapters.Make("wifi", "Wi-Fi", wired: false, origin: AddressOrigin.Dhcp, address: "192.168.101.23", prefix: 24),
        ]);
        await h.Vm.RefreshAdaptersAsync();
        Row(h, "usb").IsChecked = true;
        Assert.Equal("192.168.100.1", Row(h, "eth").AddressText);
        Assert.Equal("192.168.102.1", Row(h, "usb").AddressText);
        // 직접 넣은 값과 겹치면 자동 제안이 비켜난다
        Row(h, "eth").AddressText = "192.168.102.1";
        Assert.Equal("192.168.100.1", Row(h, "usb").AddressText);
    }

    [Fact]
    public async Task Saved_addresses_that_collide_are_replaced()
    {
        var data = new AppData();
        data.Settings.SelectedAdapters = ["eth", "usb"];
        data.Settings.Upsert(new AdapterSettings { Id = "eth", Address = "192.0.2.1" });
        data.Settings.Upsert(new AdapterSettings { Id = "usb", Address = "192.0.2.5" });
        var h = Make(data);
        await h.Vm.RefreshAdaptersAsync();
        Assert.Equal("192.0.2.1", Row(h, "eth").AddressText);
        Assert.Equal("192.168.100.1", Row(h, "usb").AddressText);
    }

    [Theory]
    [InlineData("192.0.2.1", "192.0.2.200")]
    [InlineData("192.0.2.1", "198.51.100.1")] // 고르지 않은 어댑터와 겹침
    public async Task Typed_overlap_is_shown_on_the_row_and_nothing_starts(string eth, string usb)
    {
        var h = Make(adapters:
        [
            .. Two(),
            FakeAdapters.Make("wifi", "Wi-Fi", wired: false, origin: AddressOrigin.Dhcp, address: "198.51.100.23", prefix: 24),
        ]);
        await h.Vm.RefreshAdaptersAsync();
        Row(h, "usb").IsChecked = true;
        Row(h, "eth").AddressText = eth;
        Row(h, "usb").AddressText = usb;
        await h.Vm.StartAsync();
        Assert.Empty(h.Control.Starts);
        Assert.True(Row(h, "usb").HasError);
        Assert.NotEmpty(Row(h, "usb").ErrorText);
        Row(h, "usb").AddressText = "203.0.113.1";
        Assert.False(Row(h, "usb").HasError);
    }

    // ---- 시작, 실패, 다시 시도, 중지 ----

    [Fact]
    public async Task Checked_adapters_start_in_order_with_their_own_range()
    {
        var h = await Both();
        Assert.Equal(["eth", "usb"], h.Control.Starts.Select(s => s.AdapterId));
        Assert.Equal("192.168.100.1", h.Control.Starts[0].Config.ServerAddress.ToString());
        Assert.Equal("192.168.101.1", h.Control.Starts[1].Config.ServerAddress.ToString());
        Assert.Contains("2/2", h.Vm.StateText);
        Assert.Contains("192.168.101.100", Row(h, "usb").DetailText);
        await h.Vm.StopAsync();
        Assert.False(h.Vm.IsActive);
        Assert.Empty(h.Control.States);
    }

    [Fact]
    public async Task One_failure_does_not_stop_the_others_and_can_be_retried_while_they_run()
    {
        var h = Make();
        await h.Vm.RefreshAdaptersAsync();
        Row(h, "usb").IsChecked = true;
        h.Control.Reject(ErrorCodes.OtherServer, "192.0.2.254");
        await h.Vm.StartAsync();

        Assert.Equal(2, h.Control.Starts.Count);
        Assert.Equal(SessionState.Running, h.Control.GetState("usb"));
        var failed = Row(h, "eth");
        Assert.Contains("192.0.2.254", failed.ErrorText);
        Assert.True(failed.CanRetry);
        Assert.True(failed.CanEditAddress);
        Assert.False(Row(h, "usb").CanEditAddress);
        Assert.Contains("1/2", h.Vm.StateText);
        var message = Assert.Single(h.Vm.Messages);
        Assert.Equal("Ethernet", message.Source);
        Assert.True(message.OnRow);

        await h.Vm.RetryAsync(failed);
        Assert.Equal(["eth", "usb", "eth"], h.Control.Starts.Select(s => s.AdapterId));
        Assert.False(failed.HasError);
        Assert.Empty(h.Vm.Messages);
        Assert.Contains("2/2", h.Vm.StateText);
    }

    [Fact]
    public async Task Confirmations_name_the_adapter_and_a_refusal_skips_only_that_one()
    {
        var h = Make();
        await h.Vm.RefreshAdaptersAsync();
        Row(h, "usb").IsChecked = true;
        h.Control.Reject(ErrorCodes.ConnectedNetwork, "true", "false");
        h.Control.Reject(ErrorCodes.Unverified, "timeout");
        h.Answers.Enqueue(false);
        h.Answers.Enqueue(true);
        await h.Vm.StartAsync();

        Assert.Equal(2, h.Confirms.Count);
        Assert.Contains("Ethernet", h.Confirms[0].Message);
        Assert.Contains("USB LAN", h.Confirms[1].Message);
        Assert.Equal(["eth", "usb", "usb"], h.Control.Starts.Select(s => s.AdapterId));
        Assert.True(h.Control.Starts[2].AllowUnverified);
        Assert.False(h.Control.Starts[2].AllowConnectedNetwork);
        Assert.Equal(SessionState.Running, h.Control.GetState("usb"));
        Assert.True(Row(h, "eth").CanRetry);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refused_elevation_is_not_asked_again_for_the_other_adapters(bool cancelled)
    {
        var h = Make();
        await h.Vm.RefreshAdaptersAsync();
        Row(h, "usb").IsChecked = true;
        h.Control.OnStart.Enqueue(request =>
        {
            if (cancelled) h.Control.TellOn(null, NoticeCodes.ElevationCancelled);
            else h.Control.FailOn(null, ErrorCodes.HelperLaunchFailed, "x");
            h.Control.Set(request.AdapterId, SessionState.Stopped);
            return Task.FromResult(false);
        });
        await h.Vm.StartAsync();
        Assert.Single(h.Control.Starts);
        Assert.False(h.Vm.IsActive);
        Assert.Single(h.Vm.Messages);
        // 새로 누르면 다시 시도한다
        await h.Vm.StartAsync();
        Assert.Equal(3, h.Control.Starts.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_a_connected_adapter_blocks_an_overlapping_subnet(bool up)
    {
        var spare = FakeAdapters.Make("spare", "Spare") with
        {
            Address = System.Net.IPAddress.Parse("192.0.2.9"), PrefixLength = 24, IsUp = up,
        };
        var h = Make(adapters: [FakeAdapters.Make("eth", "Ethernet"), spare]);
        await h.Vm.RefreshAdaptersAsync();
        Row(h, "spare").IsChecked = false;
        Row(h, "eth").IsChecked = true;
        Row(h, "eth").AddressText = "192.0.2.1";
        await h.Vm.StartAsync();
        Assert.Equal(up ? 0 : 1, h.Control.Starts.Count);
        Assert.Equal(up, Row(h, "eth").HasError);
    }

    [Fact]
    public async Task A_start_that_completes_after_stop_is_stopped_again()
    {
        var h = Make();
        await h.Vm.RefreshAdaptersAsync();
        var gate = new TaskCompletionSource();
        h.Control.OnStart.Enqueue(async request =>
        {
            await gate.Task;
            h.Control.Set(request.AdapterId, SessionState.Running);
            return true;
        });
        var start = h.Vm.StartAsync();
        await Until(() => h.Control.Starts.Count == 1);
        await h.Vm.StopAsync();
        gate.SetResult();
        await start;
        Assert.Equal(SessionState.Stopped, h.Control.GetState("eth"));
        Assert.False(h.Vm.IsActive);
    }

    [Fact]
    public async Task Stop_during_start_leaves_the_rest_unstarted()
    {
        var h = Make();
        await h.Vm.RefreshAdaptersAsync();
        Row(h, "usb").IsChecked = true;
        var gate = new TaskCompletionSource<bool>();
        h.Control.OnStart.Enqueue(_ => gate.Task);
        var start = h.Vm.StartAsync();
        await Until(() => h.Control.Starts.Count == 1);
        Assert.NotEmpty(Row(h, "usb").StatusText); // 대기 중
        await h.Vm.StopAsync();
        gate.SetResult(false);
        await start;
        Assert.Single(h.Control.Starts);
        Assert.False(h.Vm.IsActive);
        Assert.Equal("", Row(h, "usb").StatusText);
    }

    [Fact]
    public async Task Running_state_of_an_unlisted_adapter_keeps_the_stop_button()
    {
        var h = Make();
        await h.Vm.RefreshAdaptersAsync();
        h.Control.Set("gone", SessionState.Running);
        Assert.True(h.Vm.CanStop);
        h.Control.Set("gone", SessionState.Stopped);
        Assert.True(h.Vm.CanStart);
    }

    [Fact]
    public async Task The_next_adapter_starts_after_the_state_of_the_previous_one_is_applied()
    {
        // 화면 스레드처럼 알림이 나중에 처리되는 경우
        var queue = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        var h = new Harness(before: x => x.Adapters.List = Two(), post: queue.Enqueue);
        await h.Vm.RefreshAdaptersAsync();
        Row(h, "usb").IsChecked = true;
        var seen = false;
        h.Control.Accept();
        h.Control.OnStart.Enqueue(request =>
        {
            seen = Row(h, "eth").IsRunning;
            h.Control.Set(request.AdapterId, SessionState.Running);
            return Task.FromResult(true);
        });
        var start = h.Vm.StartAsync();
        await Until(() =>
        {
            while (queue.TryDequeue(out var action)) action();
            return start.IsCompleted;
        });
        await start;
        Assert.True(seen);
    }

    [Fact]
    public async Task A_removed_adapter_leaves_the_list_once_it_is_not_active()
    {
        var h = Make();
        await h.Vm.RefreshAdaptersAsync();
        h.Control.Reject(ErrorCodes.NoLink, "Ethernet");
        await h.Vm.StartAsync();
        h.Adapters.List.RemoveAt(0);
        await h.Vm.RefreshAdaptersAsync();
        Assert.Equal(["usb"], h.Vm.Adapters.Select(a => a.Id));
        var message = Assert.Single(h.Vm.Messages);
        Assert.False(message.OnRow);
        Assert.Equal("Ethernet", message.Source);
    }

    [Fact]
    public async Task Restore_clears_the_reasons_on_the_rows()
    {
        var h = Make();
        await h.Vm.RefreshAdaptersAsync();
        h.Control.Reject(ErrorCodes.RestoreFailed, "x");
        await h.Vm.StartAsync();
        Assert.True(Row(h, "eth").HasError);
        await h.Vm.RestoreAsync();
        Assert.False(Row(h, "eth").HasError);
    }

    // ---- 어댑터별 상태 ----

    [Fact]
    public async Task A_stopped_adapter_cancels_only_its_own_scans()
    {
        var h = await Both();
        h.Control.LeaseOn("eth", LeaseEventKind.Granted, h.MakeLease(MacA, "192.168.100.100"));
        h.Control.LeaseOn("usb", LeaseEventKind.Granted, h.MakeLease(MacB, "192.168.101.100"));
        h.Advance(2);
        await Until(() => h.Scan.Calls.Count == 2);
        h.Control.Set("usb", SessionState.Stopped);
        await Until(() => h.Scan.Calls.Single(c => c.Address.ToString() == "192.168.101.100").Cancel.IsCancellationRequested);
        var other = h.Scan.Calls.Single(c => c.Address.ToString() == "192.168.100.100");
        Assert.False(other.Cancel.IsCancellationRequested);
        Assert.True(h.Card(MacA).CanRecheck);
        Assert.False(h.Card(MacB).CanRecheck);
        other.Finish(Ssh);
        await Until(() => h.Vm.PendingScans == 0);
        Assert.Equal([22], Ports(h, MacA));
    }

    private static int[] Ports(Harness h, MacAddress mac) => h.Ports(mac);

    [Fact]
    public async Task Link_loss_discards_results_only_on_that_adapter()
    {
        var h = await Both();
        h.Control.LeaseOn("eth", LeaseEventKind.Granted, h.MakeLease(MacA, "192.168.100.100"));
        h.Control.LeaseOn("usb", LeaseEventKind.Granted, h.MakeLease(MacB, "192.168.101.100"));
        h.Advance(2);
        await Until(() => h.Scan.Calls.Count == 2);
        h.Control.TellOn("usb", NoticeCodes.LinkDown, "USB LAN");
        h.Control.TellOn("eth", NoticeCodes.LinkDown, "Ethernet");
        Assert.Equal(2, h.Vm.Messages.Count(m => m.Code == NoticeCodes.LinkDown));
        h.Control.TellOn("eth", NoticeCodes.LinkUp, "Ethernet");
        Assert.Equal("USB LAN", Assert.Single(h.Vm.Messages, m => m.Code == NoticeCodes.LinkDown).Source);
        foreach (var call in h.Scan.Calls.ToList()) call.Finish(Ssh);
        await Until(() => h.Vm.PendingScans == 0);
        Assert.Equal([22], Ports(h, MacA));
        Assert.Empty(Ports(h, MacB));
    }

    [Fact]
    public async Task Adapter_names_appear_only_when_two_are_running()
    {
        var h = await Both();
        h.Control.LeaseOn("usb", LeaseEventKind.Granted, h.MakeLease(MacB, "192.168.101.100"));
        Assert.Equal("USB LAN", h.Card(MacB).AdapterName);
        Assert.Contains("USB LAN", h.Alerts[0].Text + h.Alerts[0].Detail);
        h.Advance(30);
        Assert.Contains("Ethernet", Assert.Single(h.Vm.Advices).Text);
        h.Control.FailOn("eth", ErrorCodes.TransportFailed, "x");
        Assert.Equal("Ethernet", h.Vm.Messages[^1].Source);

        h.Control.Set("usb", SessionState.Stopped);
        Assert.Equal("", h.Card(MacB).AdapterName);
    }

    [Fact]
    public async Task A_single_adapter_shows_no_names()
    {
        var h = Make();
        await h.StartAsync();
        h.Grant(MacA, "192.168.100.100");
        Assert.Equal("", h.Card(MacA).AdapterName);
        Assert.DoesNotContain("Ethernet", h.Alerts[0].Text + h.Alerts[0].Detail);
        h.Control.TellOn("eth", NoticeCodes.LinkDown, "Ethernet");
        Assert.Equal("", Assert.Single(h.Vm.Messages).Source);
        h.Control.TellOn("eth", NoticeCodes.LinkUp, "Ethernet");
        h.Advance(30);
        Assert.DoesNotContain("Ethernet", h.Vm.AdviceText);
    }

    [Fact]
    public async Task Errors_from_adapters_that_are_not_listed_are_shown_with_their_id()
    {
        var h = Make();
        await h.Vm.RefreshAdaptersAsync();
        h.Control.FailOn("{gone-usb}", ErrorCodes.RestoreFailed, "x");
        var message = Assert.Single(h.Vm.Messages);
        Assert.Equal("{gone-usb}", message.Source);
        Assert.False(message.OnRow);
        h.Control.Set("{gone-usb}", SessionState.Faulted);
        Assert.True(h.Vm.CanRestore);
    }

    [Fact]
    public async Task The_same_message_is_kept_once_per_adapter()
    {
        var h = await Both();
        foreach (var id in new[] { "eth", "usb", "eth" }) h.Control.TellOn(id, NoticeCodes.SendFailed, "x");
        Assert.Equal(2, h.Vm.Messages.Count);
    }

    [Fact]
    public async Task Diagnosis_is_kept_per_adapter()
    {
        var h = await Both();
        h.Control.SeenOn("usb", DhcpActivityKind.Discover, MacB);
        h.Control.LeaseOn("eth", LeaseEventKind.Granted, h.MakeLease(MacA, "192.168.100.100"));
        h.Advance(30);
        Assert.False(h.Vm.HasAdvice);
        h.Control.LeaseOn("eth", LeaseEventKind.PoolExhausted, null);
        h.Control.TellOn("usb", NoticeCodes.LinkDown, "USB LAN");
        Assert.Equal(["usb"], h.Vm.Advices.Select(a => a.AdapterId));
        Assert.Equal(AdviceKind.NoLink, h.Vm.AdviceKind);
    }

    // ---- 장비가 옮겨 가는 경우 ----

    [Fact]
    public async Task A_device_that_moves_keeps_one_card_and_ignores_late_events_from_the_old_adapter()
    {
        var h = await Both();
        h.Control.LeaseOn("eth", LeaseEventKind.Granted, h.MakeLease(MacA, "192.168.100.100"));
        await h.ScanAfter(2, Ssh);
        h.Advance(20);
        h.Control.LeaseOn("usb", LeaseEventKind.Granted, h.MakeLease(MacA, "192.168.101.100"));
        var card = h.Card(MacA);
        Assert.Equal(("192.168.101.100", "USB LAN"), (card.IpText, card.AdapterName));
        Assert.Empty(card.Services);

        h.Control.LeaseOn("eth", LeaseEventKind.Released,
            h.MakeLease(MacA, "192.168.100.100") with { ExpiresAt = h.Time.GetUtcNow() });
        Assert.False(card.IsOffline);
        Assert.Equal("192.168.101.100", card.IpText);
        Assert.Equal("192.168.101.100", Assert.Single(h.Data.Leases).Address);
        h.Control.LeaseOn("eth", LeaseEventKind.Declined, h.MakeLease(MacA, "192.168.100.100"));
        Assert.False(card.IsOffline);
        Assert.Single(h.Data.Leases);
        // 새 어댑터의 반납은 반영한다
        h.Control.LeaseOn("usb", LeaseEventKind.Released,
            h.MakeLease(MacA, "192.168.101.100") with { ExpiresAt = h.Time.GetUtcNow() });
        Assert.True(card.IsOffline);
    }

    // ---- 예약, 설정, CSV ----

    [Fact]
    public async Task Reservations_go_to_the_adapter_of_their_subnet()
    {
        var data = new AppData();
        data.Reservations[MacA.ToString()] = "192.168.100.30";
        data.Reservations[MacB.ToString()] = "192.168.101.30";
        data.Reservations[MacC.ToString()] = "203.0.113.30";
        var h = await Both(data);
        Assert.Equal([MacA], h.Control.Starts[0].Config.Reservations.Keys);
        Assert.Equal([MacB], h.Control.Starts[1].Config.Reservations.Keys);
        var note = Assert.Single(h.Vm.Messages, m => m.Code == "app.reservations-skipped");
        Assert.Contains("1", note.Text);

        await h.Vm.ToggleReservationAsync(Granted(h, new MacAddress(0x020000000078), "usb", "192.168.101.100"));
        await Until(() => h.Control.Reservations.Count > 0);
        Assert.Equal(["192.168.100.30", "192.168.101.100", "192.168.101.30"],
            h.Control.Reservations[^1].Values.Select(a => a.ToString()).Order());
    }

    private static DeviceCardViewModel Granted(Harness h, MacAddress mac, string adapter, string ip)
    {
        h.Control.LeaseOn(adapter, LeaseEventKind.Granted, h.MakeLease(mac, ip));
        return h.Card(mac);
    }

    [Fact]
    public async Task Each_adapter_has_its_own_pool_in_the_settings()
    {
        var h = Make();
        await h.Vm.RefreshAdaptersAsync();
        Row(h, "usb").IsChecked = true;
        var s = new SettingsViewModel(h.Vm);
        Assert.Equal(["Ethernet", "USB LAN"], s.Pools.Select(p => p.Name));
        s.Pools[1].First = "192.168.101.10";
        s.Pools[1].Last = "192.168.101.20";
        s.AddReservation();
        s.Reservations[0].Mac = MacA.ToString();
        s.Reservations[0].Address = "192.168.101.5"; // 둘째 어댑터의 대역
        Assert.True(s.Save());
        await h.Vm.StartAsync();
        Assert.Equal("192.168.100.100", h.Control.Starts[0].Config.PoolFirst.ToString());
        Assert.Equal("192.168.101.10", h.Control.Starts[1].Config.PoolFirst.ToString());

        var bad = new SettingsViewModel(h.Vm);
        bad.Pools[1].First = "192.168.100.10"; // 다른 어댑터의 대역
        bad.Pools[1].Last = "192.168.100.20";
        Assert.False(bad.Save());
        Assert.NotEmpty(bad.Pools[1].Error);
        Assert.Empty(bad.Pools[0].Error);

        var later = new SettingsViewModel(h.Vm);
        later.Pools[1].First = "192.168.101.11";
        Assert.True(later.Save());
        Assert.True(later.NeedsRestart);
    }

    [Fact]
    public async Task Export_has_the_adapter_of_each_device()
    {
        var h = await Both();
        h.Control.LeaseOn("usb", LeaseEventKind.Granted, h.MakeLease(MacB, "192.168.101.100"));
        h.Control.LeaseOn("eth", LeaseEventKind.Granted, h.MakeLease(MacA, "192.168.100.100"));
        await h.Vm.StopAsync();
        var buffer = new MemoryStream();
        h.Vm.PickExportFile = _ => Task.FromResult<Stream?>(buffer);
        await h.Vm.ExportAsync();
        var text = Encoding.UTF8.GetString(buffer.ToArray());
        Assert.Contains(",DHCP,Ethernet,", text);
        Assert.Contains(",DHCP,USB LAN,", text);
    }

    // ---- 화면 ----

    [AvaloniaFact]
    public async Task Many_adapters_scroll_and_a_failed_row_offers_retry()
    {
        var h = Make(adapters: [.. Enumerable.Range(1, 12).Select(i => FakeAdapters.Make($"a{i:00}", $"Ethernet {i:00}"))]);
        var window = new MainWindow(h.Vm) { Width = 520, Height = 600 };
        window.Show();
        await h.Vm.RefreshAdaptersAsync();
        Dispatcher.UIThread.RunJobs();
        var scroll = window.GetVisualDescendants().OfType<ScrollViewer>().Single(c => c.Name == "AdapterScroll");
        Assert.InRange(scroll.Bounds.Height, 60, 200);
        Assert.True(scroll.Extent.Height > scroll.Viewport.Height);

        h.Control.Reject(ErrorCodes.OtherServer, "192.0.2.254");
        await h.Vm.StartAsync();
        Dispatcher.UIThread.RunJobs();
        var retry = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RetryButton" && b.IsEffectivelyVisible);
        Assert.True(retry.IsEffectivelyEnabled);
        retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => h.Control.Starts.Count == 2);
        window.CloseForExit();
    }
}
