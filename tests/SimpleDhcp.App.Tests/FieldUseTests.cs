using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SimpleDhcp.App.Services;
using SimpleDhcp.App.ViewModels;
using SimpleDhcp.App.Views;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Diagnostics;
using SimpleDhcp.Core.Services;
using SimpleDhcp.Core.Storage;
using SimpleDhcp.Platform;
using static SimpleDhcp.App.Tests.Harness;

namespace SimpleDhcp.App.Tests;

public class FieldUseTests
{
    // ---- 연결 진단 ----

    [Fact]
    public async Task Advice_appears_only_while_running_and_follows_the_events()
    {
        var h = new Harness();
        Assert.False(h.Vm.HasAdvice);
        await h.StartAsync();
        Assert.False(h.Vm.HasAdvice);
        h.Advance(30);
        Assert.Equal(AdviceKind.NoRequest, h.Vm.AdviceKind);
        Assert.Contains("static IP", h.Vm.AdviceText);

        h.Control.Seen(DhcpActivityKind.Discover, MacA);
        h.Control.Seen(DhcpActivityKind.Offer, MacA);
        Assert.False(h.Vm.HasAdvice);
        h.Advance(10);
        Assert.Equal(AdviceKind.OfferNotAccepted, h.Vm.AdviceKind);
        h.Grant(MacA, "192.168.100.100");
        Assert.False(h.Vm.HasAdvice);
        h.Advance(60);
        Assert.False(h.Vm.HasAdvice);

        h.Control.Tell(NoticeCodes.LinkDown, "Ethernet");
        Assert.Equal(AdviceKind.NoLink, h.Vm.AdviceKind);
        h.Control.Tell(NoticeCodes.LinkUp, "Ethernet");
        Assert.False(h.Vm.HasAdvice);
        await h.Vm.StopAsync();
        h.Advance(60);
        Assert.False(h.Vm.HasAdvice);
        Assert.Equal("", h.Vm.AdviceText);
    }

    [Fact]
    public async Task Advice_shows_a_full_pool_and_a_slow_wired_link_in_korean()
    {
        var h = new Harness(language: "ko", before: x => x.Adapters.List = [FakeAdapters.Make("eth", "Ethernet") with { LinkSpeed = 100_000_000 }]);
        await h.StartAsync();
        Assert.Equal(AdviceKind.SlowLink, h.Vm.AdviceKind);
        Assert.True(h.Vm.IsAdviceInfo);
        Assert.Contains("100Mbps", h.Vm.AdviceText);
        h.Control.Lease(LeaseEventKind.PoolExhausted, null);
        Assert.Equal(AdviceKind.PoolExhausted, h.Vm.AdviceKind);
        Assert.False(h.Vm.IsAdviceInfo);
        Assert.Contains("범위", h.Vm.AdviceText);
    }

    [Fact]
    public async Task A_slow_wireless_link_is_not_mentioned()
    {
        var h = new Harness(before: x => x.Adapters.List =
            [FakeAdapters.Make("wifi", "Wi-Fi", wired: false) with { LinkSpeed = 100_000_000 }]);
        await h.StartAsync();
        Assert.False(h.Vm.HasAdvice);
    }

    [AvaloniaFact]
    public async Task The_advice_line_is_drawn_above_the_devices_with_the_find_button()
    {
        var h = new Harness();
        var window = new MainWindow(h.Vm);
        window.Show();
        await h.StartAsync();
        Dispatcher.UIThread.RunJobs();
        var line = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "AdviceLine");
        Assert.False(line.IsVisible);
        h.Advance(30);
        Dispatcher.UIThread.RunJobs();
        Assert.True(line.IsEffectivelyVisible);
        Assert.Equal("AdviceFindButton", Assert.Single(line.GetVisualDescendants().OfType<Button>()).Name);
        window.CloseForExit();
    }

    // ---- SSH와 TELNET ----

    private static ServiceViewModel Chip(Harness h, int port) => h.Card(MacA).Services.Single(s => s.Info.Port == port);

    private static async Task<Harness> WithServices(FakeTerminal terminal, Action<AppData>? settings = null)
    {
        var data = new AppData();
        settings?.Invoke(data);
        var h = new Harness(data, terminal: terminal);
        await h.StartAsync();
        h.Grant(MacA, "192.168.100.100", "alpha");
        await h.ScanAfter(2, Ssh, new ServiceInfo(2323, ServiceKind.Telnet, true, "login:"), Http);
        return h;
    }

    [Fact]
    public async Task Clicking_ssh_or_telnet_opens_the_terminal_with_the_settings()
    {
        var terminal = new FakeTerminal();
        var h = await WithServices(terminal, d => d.Settings.SshUser = "pi");
        await h.Vm.UseServiceAsync(h.Card(MacA), Chip(h, 22));
        Assert.Contains("ssh pi@192.168.100.100", h.Card(MacA).CopiedText);
        await h.Vm.UseServiceAsync(h.Card(MacA), Chip(h, 2323));
        Assert.Equal([(ServiceKind.Ssh, 22), (ServiceKind.Telnet, 2323)], terminal.Opened.Select(o => (o.Kind, o.Port)));
        Assert.Equal(new TerminalSettings("pi", "", ""), terminal.Opened[0].Settings);
        Assert.Empty(h.Copied);
    }

    [Fact]
    public async Task A_failed_launch_explains_why_and_copies_the_command()
    {
        var terminal = new FakeTerminal { Result = TerminalError.NoTelnet };
        var h = await WithServices(terminal);
        await h.Vm.UseServiceAsync(h.Card(MacA), Chip(h, 2323));
        Assert.Equal("telnet 192.168.100.100 2323", Assert.Single(h.Copied));
        Assert.Contains("PuTTY", Assert.Single(h.Vm.Messages).Text);
    }

    [Theory]
    [InlineData("bad-user")]
    [InlineData("user-required")]
    [InlineData("bad-arguments")]
    [InlineData("program-not-found")]
    [InlineData("no-ssh")]
    [InlineData("no-telnet")]
    [InlineData("no-terminal")]
    [InlineData("launch-failed")]
    public void Every_terminal_error_has_both_languages(string code)
    {
        var error = Enum.Parse<TerminalError>(code.Replace("-", ""), ignoreCase: true);
        Assert.Equal("app.terminal-" + code, MainViewModel.TerminalMessageCode(error));
        foreach (var language in new[] { "ko", "en" })
            Assert.NotEmpty(Core.Text.Strings.Get("app.terminal-" + code, language));
    }

    [Fact]
    public async Task The_card_offers_the_commands_to_copy()
    {
        var h = await WithServices(new FakeTerminal());
        var card = h.Card(MacA);
        Assert.True(card.HasCommands);
        Assert.Equal(["ssh 192.168.100.100", "telnet 192.168.100.100 2323"], card.Commands);
        await h.Vm.CopyCommandAsync(card, card.Commands[0]);
        Assert.Equal("ssh 192.168.100.100", Assert.Single(h.Copied));

        var settings = new SettingsViewModel(h.Vm) { SshUser = "root" };
        Assert.True(settings.Save());
        Assert.Equal("ssh root@192.168.100.100", card.Commands[0]);
    }

    [AvaloniaFact]
    public async Task The_card_menu_copies_the_chosen_command_with_underscores_intact()
    {
        var data = new AppData();
        data.Settings.SshUser = "my_user";
        var h = new Harness(data, terminal: new FakeTerminal());
        var window = new MainWindow(h.Vm);
        window.Show();
        // 창이 건 실제 클립보드 처리를 시험용으로 바꾼다
        h.Vm.SetClipboard = text => { h.Copied.Add(text); return Task.CompletedTask; };
        await h.StartAsync();
        h.Grant(MacA, "192.168.100.100");
        await h.ScanAfter(2, Ssh);
        Dispatcher.UIThread.RunJobs();

        var card = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "Card");
        card.ContextMenu!.Open(card);
        Dispatcher.UIThread.RunJobs();
        var menu = card.ContextMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, h.Vm.L.MenuCopyCommand));
        Assert.True(menu.IsVisible);
        menu.IsSubMenuOpen = true;
        Dispatcher.UIThread.RunJobs();
        var item = Assert.IsType<MenuItem>(menu.ContainerFromIndex(0));
        Assert.Contains(item.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "ssh my_user@192.168.100.100");
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("ssh my_user@192.168.100.100", Assert.Single(h.Copied));
        window.CloseForExit();
    }

    [Fact]
    public void Settings_keep_the_terminal_fields_and_reject_bad_ones()
    {
        var h = new Harness();
        var bad = new SettingsViewModel(h.Vm) { SshUser = "a b", TerminalProgram = @"..\x.exe", TerminalArguments = "\"{ip}" };
        Assert.False(bad.Save());
        Assert.NotEmpty(bad.SshUserError);
        Assert.NotEmpty(bad.TerminalProgramError);
        Assert.NotEmpty(bad.TerminalArgumentsError);
        var orphan = new SettingsViewModel(h.Vm) { TerminalArguments = "{ip}" };
        Assert.False(orphan.Save());
        Assert.NotEmpty(orphan.TerminalArgumentsError);

        var good = new SettingsViewModel(h.Vm) { SshUser = " pi ", TerminalProgram = " putty ", TerminalArguments = "-ssh {user}@{ip}" };
        Assert.True(good.Save());
        var s = h.Data.Settings;
        Assert.Equal(("pi", "putty", "-ssh {user}@{ip}"), (s.SshUser, s.TerminalProgram, s.TerminalArguments));
        var again = new SettingsViewModel(h.Vm);
        Assert.Equal(("pi", "putty", "-ssh {user}@{ip}"), (again.SshUser, again.TerminalProgram, again.TerminalArguments));
    }

    // ---- CSV ----

    [Fact]
    public async Task Export_writes_the_devices_seen_in_this_run()
    {
        var data = new AppData();
        var old = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        data.Leases.Add(new LeaseRecord { Mac = MacB.ToString(), Address = "192.168.100.150", GrantedAt = old, ExpiresAt = old });
        var h = new Harness(data);
        Assert.False(h.Vm.CanExport);
        await h.StartAsync();
        h.Grant(MacA, "192.168.100.100", "=cmd");
        Assert.True(h.Vm.CanExport);
        h.Vm.BeginEdit(h.Card(MacA));
        h.Card(MacA).EditText = "+bench";
        h.Vm.CommitEdit(h.Card(MacA));
        await h.ScanAfter(2, Ssh);

        var buffer = new MemoryStream();
        var names = new List<string>();
        h.Vm.PickExportFile = name => { names.Add(name); return Task.FromResult<Stream?>(buffer); };
        await h.Vm.ExportAsync();
        Assert.EndsWith(".csv", Assert.Single(names));
        var bytes = buffer.ToArray();
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes.Take(3));
        var lines = Encoding.UTF8.GetString(bytes[3..]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length); // 저장 파일에만 있는 장비는 넣지 않는다
        Assert.StartsWith($"'+bench,192.168.100.100,{MacA},", lines[1]);
        Assert.Contains(",'=cmd,DHCP,", lines[1]);
        Assert.EndsWith(",22 SSH", lines[1]);
    }

    [Fact]
    public async Task First_seen_is_kept_across_grants_and_last_seen_moves()
    {
        var data = new AppData();
        var old = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        data.Leases.Add(new LeaseRecord { Mac = MacB.ToString(), Address = "192.168.100.150", GrantedAt = old, ExpiresAt = old });
        var h = new Harness(data);
        await h.StartAsync();
        var first = h.Time.GetUtcNow();
        h.Grant(MacA, "192.168.100.100");
        h.Grant(MacB, "192.168.100.150");
        h.Advance(600);
        h.Control.Lease(LeaseEventKind.Renewed, h.MakeLease(MacA, "192.168.100.100"));
        h.Grant(MacB, "192.168.100.151");

        var records = h.Data.Leases.ToDictionary(r => r.Mac, r => r.FirstSeenAt);
        Assert.Equal(first, records[MacA.ToString()]);
        Assert.Equal(old, records[MacB.ToString()]); // 예전 파일의 기록은 그때의 부여 시각을 쓴다
        var rows = h.Vm.ExportRows().ToDictionary(r => r.Mac);
        Assert.Equal(h.Time.GetUtcNow(), rows[MacA.ToString()].LastSeen);
        Assert.Equal(first, rows[MacA.ToString()].FirstSeen);
    }

    [Fact]
    public async Task Export_cancel_and_failure()
    {
        var h = new Harness();
        await h.StartAsync();
        h.Grant(MacA, "192.168.100.100");
        h.Vm.PickExportFile = _ => Task.FromResult<Stream?>(null);
        await h.Vm.ExportAsync();
        Assert.Empty(h.Vm.Messages);
        h.Vm.PickExportFile = _ => throw new UnauthorizedAccessException("denied");
        await h.Vm.ExportAsync();
        Assert.Equal("app.export-failed", Assert.Single(h.Vm.Messages).Code);
        h.Vm.Forget(h.Card(MacA));
        Assert.False(h.Vm.CanExport);
    }

    [AvaloniaFact]
    public async Task The_export_button_appears_once_a_device_is_seen()
    {
        var h = new Harness();
        var window = new MainWindow(h.Vm);
        window.Show();
        await h.StartAsync();
        Dispatcher.UIThread.RunJobs();
        var button = window.GetVisualDescendants().OfType<Button>().First(b => b.Name == "ExportButton");
        Assert.False(button.IsVisible);
        h.Grant(MacA, "192.168.100.100");
        Dispatcher.UIThread.RunJobs();
        Assert.True(button.IsEffectivelyVisible);
        window.CloseForExit();
    }
}
