using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SimpleDhcp.App.Services;
using SimpleDhcp.App.ViewModels;
using SimpleDhcp.App.Views;
using SimpleDhcp.Core.Tftp;
using SimpleDhcp.Platform;
using static SimpleDhcp.App.Tests.Harness;

namespace SimpleDhcp.App.Tests;

/// <summary>작은 창에서도 장비 목록이 보이고 나머지는 스크롤로 닿는다.</summary>
public class LayoutTests
{
    private static T Find<T>(Visual root, string name) where T : Control
        => root.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    private static void Run() => Dispatcher.UIThread.RunJobs();

    /// <summary>어댑터 3개, TFTP(전송 4개), 알림 1개, 진단 줄.</summary>
    private static async Task<(Harness, MainWindow, DirectoryInfo)> Crowded(double width, double height)
    {
        var folder = Directory.CreateTempSubdirectory("sdhcp-layout");
        var h = new Harness(language: "ko", before: x =>
        {
            x.Adapters.List = [FakeAdapters.Make("eth", "Ethernet"), FakeAdapters.Make("usb", "USB LAN"),
                FakeAdapters.Make("usb2", "USB LAN 2")];
            x.Data.Settings.Tftp = true;
            x.Data.Settings.TftpFolder = folder.FullName;
        });
        var window = new MainWindow(h.Vm);
        window.Show();
        await h.Vm.RefreshAdaptersAsync();
        foreach (var row in h.Vm.Adapters) row.IsChecked = true;
        await h.Vm.StartAsync();
        h.Advance(31);
        h.Control.TellOn("eth", NoticeCodes.FirewallManual, "sudo ufw allow in on eth0 to any port 67 proto udp");
        for (var i = 1; i <= 4; i++)
            h.Vm.OnTransfer(new TftpUpdate("eth", 1, new TftpTransferEvent(i, TftpTransferState.Completed,
                new IPEndPoint(IPAddress.Parse("192.0.2.100"), 40000), false, $"firmware{i}.bin", 100, 100,
                TimeSpan.FromSeconds(1), null, [])));
        window.Width = width;
        window.Height = height;
        Run();
        Assert.True(h.Vm.ShowTransfers);
        Assert.True(h.Vm.HasAdvice);
        Assert.Single(h.Vm.Messages);
        return (h, window, folder);
    }

    private static Rect In(Control control, Visual root)
        => new(control.TranslatePoint(default, root)!.Value, control.Bounds.Size);

    /// <summary>스크롤해서 창 안에 들어오고, 감싼 스크롤 칸에 가려지지 않는다.</summary>
    private static void Reachable(Window window, Control control)
    {
        control.BringIntoView();
        Run();
        Assert.True(control.IsEffectivelyVisible, control.Name);
        var at = In(control, window);
        var area = new Rect(window.ClientSize);
        foreach (var scroll in control.GetVisualAncestors().OfType<ScrollViewer>()) area = area.Intersect(In(scroll, window));
        var seen = at.Intersect(area);
        Assert.True(seen.Height >= Math.Min(at.Height, 20) - 0.5 && seen.Width >= at.Width - 0.5,
            $"{control.Name ?? control.GetType().Name}: {at} is cut by {area}");
    }

    [AvaloniaFact]
    public async Task The_smallest_window_keeps_the_device_list_and_reaches_everything_else()
    {
        var (h, window, folder) = await Crowded(520, 360);
        Assert.Equal(new Size(520, 360), window.ClientSize);
        var cards = Find<ScrollViewer>(window, "CardScroll");
        Assert.True(cards.Bounds.Height >= 110, $"device list {cards.Bounds.Height}");
        // [중지]는 스크롤하지 않아도 보인다
        var stop = In(Find<Button>(window, "StopButton"), window);
        Assert.True(stop.Bottom <= 360 && stop.Right <= 520 && stop.Height > 0, $"stop {stop}");
        foreach (var name in new[] { "AdapterArea", "StateArea", "InfoScroll", "CardScroll", "TransferPanel" })
        {
            var at = In(Find<Control>(window, name), window);
            Assert.True(at.Top >= 0 && at.Bottom <= 360.5 && at.Right <= 520.5, $"{name} {at}");
        }

        // 어댑터 한 줄은 온전히 보인다
        var adapters = Find<ScrollViewer>(window, "AdapterScroll");
        var row = Find<Control>(window, "AdapterRow");
        Assert.True(adapters.Viewport.Height >= row.Bounds.Height, $"adapters {adapters.Viewport.Height} < {row.Bounds.Height}");

        Reachable(window, Find<Button>(window, "SettingsButton"));
        foreach (var check in window.GetVisualDescendants().OfType<CheckBox>().Where(c => c.Name == "AdapterCheck").ToList())
            Reachable(window, check);
        Reachable(window, Find<Button>(window, "StopButton"));
        Reachable(window, Find<Button>(window, "FindButton"));
        Reachable(window, Find<Control>(window, "MessageList"));
        foreach (var line in Find<Control>(window, "AdviceLine").GetVisualDescendants().OfType<TextBlock>()
                     .Where(t => t.IsEffectivelyVisible).ToList())
            Reachable(window, line);
        Reachable(window, Find<Button>(window, "TransferToggle"));
        var transfers = Find<ScrollViewer>(window, "TransferScroll");
        Assert.True(transfers.Viewport.Height >= 16, $"transfers {transfers.Viewport.Height}");
        window.CloseForExit();
        folder.Delete(true);
    }

    [AvaloniaFact]
    public async Task An_area_grows_with_its_content_when_there_is_room()
    {
        var (h, window, folder) = await Crowded(640, 900);
        var info = Find<ScrollViewer>(window, "InfoScroll");
        var before = info.Bounds.Height;
        h.Control.TellOn("usb", NoticeCodes.FirewallManual, "sudo ufw allow in on eth1 to any port 67 proto udp");
        Run();
        Assert.True(info.Bounds.Height > before + 20, $"{before} -> {info.Bounds.Height}");
        Assert.True(info.Extent.Height <= info.Viewport.Height + 0.5, $"{info.Extent} {info.Viewport}");
        window.CloseForExit();
        folder.Delete(true);
    }

    [AvaloniaFact]
    public async Task A_large_window_shows_every_area_at_its_full_height()
    {
        var (h, window, folder) = await Crowded(640, 900);
        foreach (var name in new[] { "InfoScroll", "AdapterScroll" })
        {
            var scroll = Find<ScrollViewer>(window, name);
            Assert.True(scroll.Extent.Height <= scroll.Viewport.Height + 0.5, $"{name} {scroll.Extent} {scroll.Viewport}");
        }
        Assert.Equal(172, Find<ScrollViewer>(window, "TransferScroll").MaxHeight);
        Assert.True(Find<ScrollViewer>(window, "CardScroll").Bounds.Height >= 110);
        window.CloseForExit();
        folder.Delete(true);
    }
}
