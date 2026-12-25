using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SimpleDhcp.App.ViewModels;
using SimpleDhcp.App.Views;
using SimpleDhcp.Platform;
using static SimpleDhcp.App.Tests.Harness;

namespace SimpleDhcp.App.Tests;

public class WindowTests
{
    private static T Find<T>(Visual root, string name) where T : Control
        => root.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    private static async Task<(Harness, MainWindow)> Show()
    {
        var h = new Harness();
        var window = new MainWindow(h.Vm);
        window.Show();
        // 화면의 SetClipboard를 그대로 쓰도록 시험용 처리를 덮은 뒤에 시작한다
        await h.StartAsync();
        h.Grant(MacA, "192.168.100.100", "alpha");
        Dispatcher.UIThread.RunJobs();
        return (h, window);
    }

    private static void Click(Window window, Control target)
    {
        var point = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(Window window, PhysicalKey key)
    {
        window.KeyPressQwerty(key, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task Alias_typed_in_the_card_survives_a_refresh_and_enter_saves_it()
    {
        var (h, window) = await Show();
        Click(window, Find<Control>(window, "AliasArea"));
        var box = Find<TextBox>(window, "AliasBox");
        Assert.True(box.IsFocused);
        window.KeyTextInput("bench");
        h.Control.Lease(Core.Dhcp.LeaseEventKind.Renewed, h.MakeLease(MacA, "192.168.100.100", "alpha"));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("bench", box.Text);
        Press(window, PhysicalKey.Enter);
        Assert.Equal("bench", h.Data.Aliases[MacA.ToString()]);
        window.CloseForExit();
    }

    [AvaloniaFact]
    public async Task Clicking_the_ip_copies_it_and_buttons_follow_the_state()
    {
        var (_, window) = await Show();
        Click(window, Find<Button>(window, "IpButton"));
        Assert.Equal("192.168.100.100", await window.Clipboard!.TryGetTextAsync());
        Assert.False(Find<CheckBox>(window, "AdapterCheck").IsEffectivelyEnabled);
        Assert.False(Find<TextBox>(window, "AddressBox").IsEffectivelyEnabled);
        Assert.True(Find<Button>(window, "StopButton").IsVisible);
        Assert.True(Find<Button>(window, "FullScanButton").IsEffectivelyEnabled);
        window.CloseForExit();
    }

    [AvaloniaFact]
    public async Task Service_chip_click_copies_the_ssh_command()
    {
        var (h, window) = await Show();
        await h.ScanAfter(2, Ssh);
        Dispatcher.UIThread.RunJobs();
        var chip = window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("chip"));
        Click(window, chip);
        Assert.Equal("ssh 192.168.100.100", await window.Clipboard!.TryGetTextAsync());
        window.CloseForExit();
    }

    [AvaloniaFact]
    public async Task Closing_the_window_asks_instead_of_closing()
    {
        var (_, window) = await Show();
        var asked = 0;
        window.CloseRequested += () => asked++;
        window.Close();
        Assert.Equal(1, asked);
        Assert.True(window.IsVisible);
        window.CloseForExit();
    }

    [AvaloniaFact]
    public void Dialogs_default_to_cancel()
    {
        var h = new Harness();
        foreach (var dialog in new[]
                 {
                     ThemedDialog.ForConfirm(new ConfirmRequest("t", "m", "r", "Continue", "Cancel")),
                     ThemedDialog.ForClose(h.Vm.L),
                 })
        {
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            var cancel = Find<Button>(dialog, "CancelButton");
            Assert.True(cancel.IsDefault);
            Assert.True(cancel.IsCancel);
            Assert.True(cancel.IsFocused);
            Press(dialog, PhysicalKey.Enter);
            Assert.False(dialog.IsVisible);
        }
    }

    [AvaloniaFact]
    public async Task Settings_window_shows_field_errors()
    {
        var h = new Harness();
        await h.Vm.RefreshAdaptersAsync();
        var window = new SettingsWindow(new SettingsViewModel(h.Vm));
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Find<TextBox>(window, "PoolFirstBox").Text = "192.0.2.1";
        Find<Button>(window, "SaveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        var error = Find<TextBlock>(window, "PoolError");
        Assert.True(error.IsVisible);
        Assert.NotEmpty(error.Text!);
        window.Close();
    }

    [AvaloniaFact]
    public async Task About_link_in_settings_opens_the_website()
    {
        var h = new Harness();
        await h.Vm.RefreshAdaptersAsync();
        var window = new SettingsWindow(new SettingsViewModel(h.Vm));
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Find<Button>(window, "WebsiteLink").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("https://nerdvana.co.kr/", Assert.Single(h.Opened).AbsoluteUri);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Notice_window_copies_on_click_and_ping_windows_are_one_per_device()
    {
        var (h, window) = await Show();
        var notices = new NoticeWindow();
        DeviceAlert? clicked = null;
        notices.Clicked += a => clicked = a;
        notices.Add(h.Alerts[0]);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, notices.Count);
        var card = notices.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("card"));
        Click(notices, card);
        Assert.Equal("192.168.100.100", clicked?.CopyText);
        notices.CloseForExit();

        var pinger = new FakePinger();
        var pings = new PingWindows(h.Vm, pinger, h.Time, a => a());
        var first = pings.Open(h.Card(MacA));
        Assert.Same(first, pings.Open(h.Card(MacA)));
        Assert.Single(pinger.Calls);
        pings.CloseAll();
        Assert.False(first.ViewModel.IsRunning);
        window.CloseForExit();
    }

    [Fact]
    public void Helper_argument_is_handled_before_anything_else()
        // 인자가 잘못된 권한 프로세스는 화면이나 파일을 만들지 않고 2로 끝난다
        => Assert.Equal(2, Program.Main(["--helper"]));
}
