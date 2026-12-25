using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SimpleDhcp.App.ViewModels;
using SimpleDhcp.App.Views;
using SimpleDhcp.Core.Storage;
using SimpleDhcp.Platform;
using static SimpleDhcp.App.Tests.Harness;

namespace SimpleDhcp.App.Tests;

/// <summary>시간 서버(NTP)의 화면(설계 14장).</summary>
public class TimeServerTests
{
    private static async Task<Harness> Ready(Action<Harness>? before = null, string language = "en")
    {
        var h = new Harness(language: language, before: before);
        await h.Vm.RefreshAdaptersAsync();
        return h;
    }

    private static async Task<Harness> Running(Action<Harness>? before = null)
    {
        var h = await Ready(before);
        await h.Vm.StartAsync();
        return h;
    }

    private static string[] Codes(Harness h) => h.Vm.Messages.Select(m => m.Code).ToArray();

    // ---- 설정 ----

    [Fact]
    public async Task The_setting_is_off_by_default_and_reaches_the_server_after_saving()
    {
        var h = await Ready();
        var s = new SettingsViewModel(h.Vm);
        Assert.False(s.TimeServer);
        await h.Vm.StartAsync();
        Assert.False(h.Control.Starts[^1].Config.TimeServer);

        s.TimeServer = true;
        Assert.True(s.Save());
        Assert.True(h.Data.Settings.TimeServer);
        // 동작 중에 바꾸면 다음 시작부터 적용된다
        Assert.True(s.NeedsRestart);
        Assert.Contains("time server", s.StatusText);

        await h.Vm.StopAsync();
        await h.Vm.StartAsync();
        Assert.True(h.Control.Starts[^1].Config.TimeServer);
        Assert.True(new SettingsViewModel(h.Vm).TimeServer);
    }

    [Theory]
    [InlineData("ko", "Windows 시간 서비스")]
    [InlineData("en", "Windows Time service")]
    public async Task Windows_explains_that_the_time_service_is_paused(string language, string name)
    {
        var h = await Ready(language: language);
        var s = new SettingsViewModel(h.Vm);
        Assert.True(s.ShowTimeServiceNote);
        Assert.Contains(name, s.L.SetTimeServerNote);
    }

    [Fact]
    public async Task Linux_does_not_show_that_sentence()
    {
        var h = await Ready(x => x.PausesTimeService = false);
        Assert.False(new SettingsViewModel(h.Vm).ShowTimeServiceNote);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Settings_window_has_the_box_and_the_note_below_it(bool windows)
    {
        var h = await Ready(x => x.PausesTimeService = windows);
        var window = new SettingsWindow(new SettingsViewModel(h.Vm)) { Height = 1400 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var box = window.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Name == "TimeServerBox");
        var note = window.GetVisualDescendants().OfType<TextBlock>().Single(c => c.Name == "TimeServiceNote");
        Assert.False(box.IsChecked);
        Assert.Equal(windows, note.IsVisible);
        if (windows) Assert.True(note.Bounds.Top >= box.Bounds.Bottom);
        window.Close();
    }

    // ---- 장비의 시각 ----

    [Fact]
    public async Task A_served_device_shows_when_it_last_got_the_time()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        var card = h.Card(MacA);
        Assert.False(card.HasTimeText);

        h.Control.Serve("eth", "192.168.100.100");
        Assert.True(card.HasTimeText);
        var first = card.TimeText;
        Assert.Contains(h.Time.GetUtcNow().ToLocalTime().ToString("HH:mm:ss"), first);
        h.Advance(30);
        h.Control.Serve("eth", "192.168.100.100");
        Assert.NotEqual(first, card.TimeText);
        // 저장하지 않는다
        Assert.False(new Harness(h.Data.Clone()).Card(MacA).HasTimeText);
    }

    [Fact]
    public async Task Unknown_devices_and_other_adapters_are_ignored()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        var dirty = h.Dirty;
        h.Control.Serve("eth", "192.168.100.200");
        h.Control.Serve("usb", "192.168.100.100");
        Assert.False(h.Card(MacA).HasTimeText);
        Assert.Single(h.Vm.Cards);
        Assert.Equal(dirty, h.Dirty);
    }

    [Fact]
    public async Task A_saved_device_is_found_by_the_subnet_of_the_running_adapter()
    {
        var first = await Running();
        first.Grant(MacA, "192.168.100.100");
        var h = await Running(x => x.Data.Leases.AddRange(first.Data.Leases));
        h.Control.Serve("eth", "192.168.100.100");
        Assert.True(h.Card(MacA).HasTimeText);
    }

    [Fact]
    public async Task Repeated_requests_within_a_second_do_not_refresh_the_card()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        var changes = 0;
        h.Card(MacA).PropertyChanged += (_, _) => changes++;
        for (var i = 0; i < 50; i++) h.Control.Serve("eth", "192.168.100.100");
        Assert.InRange(changes, 1, 2);
    }

    [AvaloniaFact]
    public async Task The_card_draws_the_time_line()
    {
        var h = new Harness();
        var window = new MainWindow(h.Vm);
        window.Show();
        await h.StartAsync();
        h.Grant(MacA, "192.168.100.100");
        h.Control.Serve("eth", "192.168.100.100");
        Dispatcher.UIThread.RunJobs();
        var line = window.GetVisualDescendants().OfType<TextBlock>().Single(c => c.Name == "TimeServedText");
        Assert.True(line.IsVisible);
        Assert.Equal(h.Card(MacA).TimeText, line.Text);
        window.CloseForExit();
    }

    // ---- 알림 ----

    [Fact]
    public async Task Stopped_notice_is_replaced_by_the_restarted_notice()
    {
        var h = await Running();
        h.Control.TellOn(null, NoticeCodes.TimeServiceStopped);
        Assert.Contains("Windows Time service", Assert.Single(h.Vm.Messages).Text);
        h.Control.TellOn(null, NoticeCodes.TimeServiceRestarted);
        Assert.Equal([NoticeCodes.TimeServiceRestarted], Codes(h));
    }

    [Fact]
    public async Task Recovery_then_pause_at_start_shows_both_in_order()
    {
        var h = await Running();
        h.Control.TellOn(null, NoticeCodes.TimeServiceRestarted);
        h.Control.TellOn(null, NoticeCodes.TimeServiceStopped);
        Assert.Equal(2, h.Vm.Messages.Count);
        Assert.Contains(NoticeCodes.TimeServiceStopped, Codes(h));
        Assert.Contains(NoticeCodes.TimeServiceRestarted, Codes(h));
    }

    [Fact]
    public async Task Other_messages_do_not_push_out_the_stopped_notice()
    {
        var h = await Running();
        h.Control.TellOn(null, NoticeCodes.TimeServiceStopped);
        foreach (var code in new[] { NoticeCodes.AddressMissing, NoticeCodes.AddressReapplied, NoticeCodes.SendFailed,
                     NoticeCodes.PacketFailed, NoticeCodes.TransportRecreated, NoticeCodes.Unverified })
            h.Control.TellOn(null, code, "x");
        // 목록 맨 위에 남아 스크롤하지 않아도 보인다
        Assert.Equal(NoticeCodes.TimeServiceStopped, h.Vm.Messages[0].Code);
        Assert.Equal(4, h.Vm.Messages.Count);
    }

    [Theory]
    [InlineData("ko")]
    [InlineData("en")]
    public async Task Start_failure_tells_how_to_start_it_and_offers_restore(string language)
    {
        var h = await Ready(language: language);
        await h.Vm.StartAsync();
        h.Control.TellOn(null, NoticeCodes.TimeServiceStopped);
        await h.Vm.StopAsync();
        h.Control.FailOn(null, ErrorCodes.TimeServiceStartFailed, "access denied");

        var message = Assert.Single(h.Vm.Messages);
        Assert.True(message.IsError);
        Assert.Contains("net start w32time", message.Text);
        Assert.Equal("access denied", message.Detail);
        Assert.True(h.Vm.CanRestore);

        await h.Vm.RestoreAsync();
        Assert.Equal(1, h.Control.Restores);
        Assert.False(h.Vm.CanRestore);
    }

    [Fact]
    public async Task Restarting_later_clears_the_start_failure_and_the_button()
    {
        var h = await Running();
        h.Control.FailOn(null, ErrorCodes.TimeServiceStartFailed, "x");
        // 동작 중에는 복원할 수 없어 중지한 뒤에 보인다
        Assert.False(h.Vm.CanRestore);
        await h.Vm.StopAsync();
        Assert.True(h.Vm.CanRestore);
        h.Control.TellOn(null, NoticeCodes.TimeServiceRestarted);
        Assert.Equal([NoticeCodes.TimeServiceRestarted], Codes(h));
        Assert.False(h.Vm.CanRestore);
    }

    [Fact]
    public async Task Start_failure_while_not_running_is_also_popped_up()
    {
        var h = await Ready();
        h.Control.FailOn(null, ErrorCodes.TimeServiceStartFailed, "x");
        Assert.True(Assert.Single(h.Alerts).IsError);
    }

    [Fact]
    public async Task Start_failure_during_a_declined_start_is_not_lost()
    {
        var h = await Ready();
        h.Control.OnStart.Enqueue(request =>
        {
            h.Control.FailOn(null, ErrorCodes.TimeServiceStartFailed, "x");
            h.Control.FailOn(request.AdapterId, ErrorCodes.ConnectedNetwork, "true", "false");
            h.Control.Set(request.AdapterId, SessionState.Stopped);
            return Task.FromResult(false);
        });
        await h.Vm.StartAsync();
        Assert.Contains(ErrorCodes.TimeServiceStartFailed, Codes(h));
        Assert.True(h.Vm.CanRestore);
    }

    // ---- 시작할 때의 복원 제안 ----

    [Theory]
    [InlineData("ko", "Windows 시간 서비스")]
    [InlineData("en", "Windows Time service")]
    public async Task Offer_for_the_time_service_alone_names_only_the_service(string language, string name)
    {
        var h = await Ready(x =>
        {
            x.Restore.Exists = true;
            x.Restore.HasEntry = false;
            x.Restore.TimeServiceStopped = true;
        }, language);
        await h.Vm.CheckRestoreAsync();
        var offer = Assert.Single(h.Confirms);
        Assert.Contains(name, offer.Message);
        Assert.Contains(name, offer.Risk);
        Assert.DoesNotContain("IP", offer.Message + offer.Risk);
        Assert.True(h.Vm.CanRestore);
        h.Control.TellOn(null, NoticeCodes.TimeServiceRestarted);
        Assert.False(h.Vm.CanRestore);
    }

    [Fact]
    public async Task Offer_for_both_names_the_adapter_and_the_service()
    {
        var h = await Ready(x =>
        {
            x.Restore.Exists = true;
            x.Restore.TimeServiceStopped = true;
        });
        await h.Vm.CheckRestoreAsync();
        var offer = Assert.Single(h.Confirms);
        Assert.Contains("Ethernet", offer.Message);
        Assert.Contains("Windows Time service", offer.Message);
        Assert.Contains("address", offer.Risk);
        Assert.Contains("Windows Time service", offer.Risk);
        // 서비스만 다시 시작해서는 남은 IP 설정이 사라지지 않는다
        h.Control.TellOn(null, NoticeCodes.TimeServiceRestarted);
        Assert.True(h.Vm.CanRestore);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Offer_for_leftover_firewall_rules_names_the_adapter(bool time)
    {
        var h = await Ready(x =>
        {
            x.Restore.Exists = true;
            x.Restore.HasEntry = false;
            x.Restore.FirewallAdapters = ["eth"];
            x.Restore.TimeServiceStopped = time;
        });
        await h.Vm.CheckRestoreAsync();
        var offer = Assert.Single(h.Confirms);
        Assert.Contains("Ethernet", offer.Message);
        Assert.Contains("firewall rule", offer.Risk);
        Assert.Equal(time, offer.Risk.Contains("Windows Time service"));
    }

    [Fact]
    public async Task Offer_names_an_adapter_with_an_address_and_rules_once()
    {
        var h = await Ready(x =>
        {
            x.Restore.Exists = true;
            x.Restore.FirewallAdapters = ["eth"];
        });
        await h.Vm.CheckRestoreAsync();
        Assert.Equal(2, Assert.Single(h.Confirms).Message.Split("Ethernet").Length);
    }

    [Fact]
    public async Task Offer_for_an_address_alone_does_not_mention_the_service()
    {
        var h = await Ready(x => x.Restore.Exists = true);
        await h.Vm.CheckRestoreAsync();
        var offer = Assert.Single(h.Confirms);
        Assert.DoesNotContain("Windows Time", offer.Message + offer.Risk);
    }

    // ---- DHCP는 동작하고 시간 서버만 실패 ----

    public static TheoryData<string> TimeErrors => new(ErrorCodes.TimeServiceStopFailed, ErrorCodes.TimePortInUse,
        ErrorCodes.TimeFirewallFailed, ErrorCodes.TimeServerFailed);

    private static void EnqueueTimeFailure(Harness h, string code) => h.Control.OnStart.Enqueue(request =>
    {
        h.Control.FailOn(request.AdapterId, code, "cause");
        h.Control.Set(request.AdapterId, SessionState.Starting);
        h.Control.Set(request.AdapterId, SessionState.Running);
        return Task.FromResult(true);
    });

    [Theory]
    [MemberData(nameof(TimeErrors))]
    public async Task The_row_shows_the_reason_and_stays_running(string code)
    {
        var h = await Ready();
        EnqueueTimeFailure(h, code);
        await h.Vm.StartAsync();
        var row = h.Vm.Adapters.Single();
        Assert.True(row.HasError);
        Assert.False(row.IsFailed);
        Assert.False(row.CanRetry);
        Assert.Equal("Running", row.StatusText);
        Assert.Contains("cause", row.ErrorText + row.ErrorDetail);
    }

    /// <summary>동작 상태 알림이 화면에 늦게 닿아도 이유가 지워지면 안 된다.</summary>
    [Fact]
    public async Task The_reason_survives_a_late_running_notification()
    {
        var queue = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        var h = new Harness(post: queue.Enqueue);
        async Task Pump(Task task)
        {
            for (var i = 0; i < 500 && !(task.IsCompleted && queue.IsEmpty); i++)
            {
                await Task.Delay(10);
                // 작업 스레드가 앞서 나갈 시간을 준 뒤에 한꺼번에 처리한다
                while (queue.TryDequeue(out var action)) action();
            }
            await task;
        }
        await Pump(h.Vm.RefreshAdaptersAsync());
        EnqueueTimeFailure(h, ErrorCodes.TimePortInUse);
        await Pump(h.Vm.StartAsync());
        var row = h.Vm.Adapters.Single();
        Assert.True(row.HasError);
        Assert.Equal("Running", row.StatusText);
    }

    [Fact]
    public async Task Stopping_keeps_the_reason_above_but_not_as_a_failed_row()
    {
        var h = await Ready();
        EnqueueTimeFailure(h, ErrorCodes.TimePortInUse);
        await h.Vm.StartAsync();
        await h.Vm.StopAsync();
        var row = h.Vm.Adapters.Single();
        Assert.False(row.HasError);
        Assert.Equal("", row.StatusText);
        var message = Assert.Single(h.Vm.Messages);
        Assert.Equal(ErrorCodes.TimePortInUse, message.Code);
        Assert.False(message.OnRow);
    }
}
