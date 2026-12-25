using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SimpleDhcp.App.Services;
using SimpleDhcp.App.ViewModels;
using SimpleDhcp.App.Views;
using SimpleDhcp.Core.Tftp;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App;

/// <summary>--demo --screenshot: 창들을 PNG로 그리고 끝낸다.</summary>
internal static partial class Screenshots
{
    private const double Scale = 1.25;

    public static async Task RunAsync(AppShell shell, string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var vm = shell.Model;
            var suffix = vm.Language;
            string File(string name) => Path.Combine(folder, $"{name}-{suffix}.png");

            await vm.RefreshAdaptersAsync();
            shell.Window.Width = 640;
            shell.Window.Height = 760;
            // 어댑터 하나만 고른 모습부터 찍는다
            var usb = vm.Adapters.Single(a => a.Id == "demo-usb");
            usb.IsChecked = false;
            await Settle();
            Save(shell.Window, File("main-stopped"));

            await vm.StartAsync();
            // OFFER를 보낸 뒤 10초 동안 REQUEST가 없으면 진단 안내가 뜬다
            for (var i = 0; i < 300 && !vm.HasAdvice; i++) await Task.Delay(100);
            if (!vm.HasAdvice) throw new InvalidOperationException("No advice appeared");
            await Settle();
            Save(shell.Window, File("main-advice"));
            shell.ReleaseDemoGrants();
            // 부여 2초 뒤의 자동 확인까지 기다린다
            await Task.Delay(3500);
            var cards = vm.Cards.OfType<DeviceCardViewModel>().ToList();
            var full = vm.FullScanAsync(cards[1]);
            await Task.Delay(700);
            await Settle();
            Save(shell.Window, File("main"));
            vm.CancelFullScan(cards[1]);
            await full;

            // 가장 좁은 창과 긴 문구
            vm.ShowSample(ErrorCodes.RestoreFileInvalid,
                ["InvalidDataException: Invalid restore file: version", @"C:\ProgramData\SimpleDhcp\restore.json"],
                NoticeCodes.FirewallManual, ["sudo ufw allow in on eth0 to any port 67 proto udp"]);
            shell.Window.Width = 520;
            await Settle();
            Save(shell.Window, File("main-narrow"));

            shell.ShowNoticeSample(new DeviceAlert(vm.L.AlertError,
                CodeText.Error(ErrorCodes.OtherServerSeen, ["192.0.2.254"], vm.Language).Text, "", null, true));
            await Settle();
            Save(shell.Notices!, File("notice"));

            var settings = new SettingsWindow(new SettingsViewModel(vm)) { Height = 1350 };
            settings.Show();
            await Settle();
            Save(settings, File("settings"));
            var model = (SettingsViewModel)settings.DataContext!;
            model.PoolFirst = "192.0.2.10";
            model.LeaseMinutes = "0";
            model.Ports = "99999";
            model.AddReservation();
            model.Reservations[^1].Mac = "xx";
            model.Save();
            await Settle();
            Save(settings, File("settings-errors"));
            settings.Close();

            var confirm = ThemedDialog.ForConfirm(new ConfirmRequest(vm.L.ConfirmTitle, vm.L.ConfirmConnected,
                vm.L.ConfirmConnectedRisk, vm.L.ConfirmContinue, vm.L.Cancel));
            confirm.Show();
            await Settle();
            Save(confirm, File("confirm"));
            confirm.Close();

            var close = ThemedDialog.ForClose(vm.L);
            close.Show();
            await Settle();
            Save(close, File("close"));
            close.Close();

            var ping = new PingWindow(shell.CreatePing(cards[0]));
            ping.Show();
            ping.ViewModel.Start();
            await Task.Delay(2500);
            await Settle();
            Save(ping, File("ping"));
            ping.Close();

            await MultiAsync(shell, usb, File);
            await TimeServerAsync(shell, usb, File);
            await TftpAsync(shell, usb, folder, File);
            await StaticAsync(shell, usb, File);

            shell.Window.ShowExiting();
            await Settle();
            Save(shell.Window, File("exiting"));
            shell.CloseForScreenshot(0);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("Screenshot failed: " + e);
            shell.CloseForScreenshot(1);
        }
    }

    /// <summary>어댑터 두 개: 목록, 동시 동작, 하나만 실패, 설정 창.</summary>
    private static async Task MultiAsync(AppShell shell, AdapterItem usb, Func<string, string> file)
    {
        var vm = shell.Model;
        // 중지 알림은 화면 스레드로 나중에 오므로 다 받은 뒤에 다음 조작을 한다
        async Task Stop()
        {
            await vm.StopAsync();
            await Settle();
            if (vm.IsActive) throw new InvalidOperationException("The demo server did not stop");
        }

        await Stop();
        foreach (var message in vm.Messages.ToList()) vm.Dismiss(message);
        shell.Window.Width = 640;
        usb.IsChecked = true;
        await Settle();
        Save(shell.Window, file("main-multi-stopped"));

        var settings = new SettingsWindow(new SettingsViewModel(vm)) { Height = 420 };
        settings.Show();
        await Settle();
        Save(settings, file("settings-multi"));
        settings.Close();

        await vm.StartAsync();
        await Task.Delay(3500);
        await Settle();
        Save(shell.Window, file("main-multi"));

        await Stop();
        shell.FailDemoAdapter(usb.Id);
        await vm.StartAsync();
        await Task.Delay(3500);
        await Settle();
        if (!usb.HasError) throw new InvalidOperationException("The demo adapter did not fail");
        Save(shell.Window, file("main-multi-error"));
        shell.Window.Width = 520;
        await Settle();
        Save(shell.Window, file("main-multi-narrow"));
        shell.Window.Width = 640;
        await Stop();
    }

    /// <summary>시간 서버: 설정, 멈춤 알림과 시각을 받아 간 카드, 다시 시작, 실패, 복원 제안.</summary>
    private static async Task TimeServerAsync(AppShell shell, AdapterItem usb, Func<string, string> file)
    {
        var vm = shell.Model;
        void Clear()
        {
            foreach (var message in vm.Messages.ToList()) vm.Dismiss(message);
        }
        async Task Stop()
        {
            await vm.StopAsync();
            await Settle();
        }

        usb.IsChecked = false;
        Clear();
        vm.Data.Settings.TimeServer = true;
        var settings = new SettingsWindow(new SettingsViewModel(vm)) { Width = 420, Height = 1420 };
        settings.Show();
        await Settle();
        Save(settings, file("settings-time"));
        settings.Close();

        await vm.StartAsync();
        await Task.Delay(3500);
        await Settle();
        if (!vm.Cards.OfType<DeviceCardViewModel>().Any(c => c.HasTimeText))
            throw new InvalidOperationException("No device got the time");
        Save(shell.Window, file("main-time"));
        shell.Window.Width = 520;
        await Settle();
        Save(shell.Window, file("main-time-narrow"));
        await Stop();
        Save(shell.Window, file("main-time-restarted"));

        shell.FailDemoTimeRestart();
        Clear();
        await vm.StartAsync();
        await Settle();
        await Stop();
        if (!vm.CanRestore) throw new InvalidOperationException("Restore is not offered");
        Save(shell.Window, file("main-time-failed"));
        shell.Window.Width = 640;

        foreach (var (name, offer, detail) in new[]
                 { ("confirm-restore-time", "restore_offer_time", ""), ("confirm-restore-both", "restore_offer_both", "Ethernet") })
        {
            var dialog = ThemedDialog.ForConfirm(new ConfirmRequest(vm.L.RestoreTitle, vm.L.Format(offer, detail).TrimEnd(),
                vm.L.Get(offer + "_risk"), vm.L.Restore, vm.L.Cancel));
            dialog.Show();
            await Settle();
            Save(dialog, file(name));
            dialog.Close();
        }
    }

    /// <summary>TFTP: 설정(정상, 오류), 최근 전송 목록(빈 것, 펼침, 좁은 창, 접음), 69번 사용 중.</summary>
    private static async Task TftpAsync(AppShell shell, AdapterItem usb, string folder, Func<string, string> file)
    {
        var vm = shell.Model;
        void Clear()
        {
            foreach (var message in vm.Messages.ToList()) vm.Dismiss(message);
        }
        async Task Stop()
        {
            await vm.StopAsync();
            await Settle();
        }

        Clear();
        vm.Data.Settings.TimeServer = false;
        var settings = vm.Data.Settings;
        // 설정 창의 캡처에는 이 PC의 경로를 넣지 않는다
        var model = new SettingsViewModel(vm) { Tftp = true, TftpFolder = @"D:\tftp", BootFile = "pxelinux.0" };
        var window = new SettingsWindow(model) { Width = 420, Height = 1700 };
        window.Show();
        await Settle();
        Save(window, file("settings-tftp"));
        model.TftpFolder = @"\\server\share";
        model.BootFile = "부팅.bin";
        model.Save();
        await Settle();
        Save(window, file("settings-tftp-errors"));
        window.Close();

        // 실제로 있는 폴더여야 시작할 때 켠다
        settings.Tftp = true;
        settings.TftpFolder = Path.GetFullPath(folder);
        shell.Window.Width = 640;
        await vm.StartAsync();
        await Task.Delay(3500);
        await Settle();
        Save(shell.Window, file("main-tftp-empty"));

        TftpUpdate Sample(int id, string ip, string name, TftpTransferState state, bool write, long bytes, long? total,
            string? error = null)
            => new("demo-eth", 1, new TftpTransferEvent(id, state, new IPEndPoint(IPAddress.Parse(ip), 40000), write, name,
                bytes, total, TimeSpan.FromSeconds(4), error, []));
        vm.OnTransfer(Sample(1, "192.0.2.102", "pxelinux.cfg/01-7c-df-a1-4b-20-9c", TftpTransferState.Failed, false, 0, null,
            "not-found"));
        vm.OnTransfer(Sample(2, "192.0.2.101", "backup/running-config-with-a-long-name.cfg", TftpTransferState.Completed, true,
            48_213, 48_213));
        vm.OnTransfer(Sample(3, "192.0.2.100", "firmware.bin", TftpTransferState.Progress, false, 13_500_000, 33_554_432));
        await Settle();
        Save(shell.Window, file("main-tftp"));
        shell.Window.Width = 520;
        await Settle();
        Save(shell.Window, file("main-tftp-narrow"));
        vm.TransfersExpanded = false;
        await Settle();
        Save(shell.Window, file("main-tftp-collapsed"));
        vm.TransfersExpanded = true;
        await Stop();

        // 가장 작은 창: 어댑터 둘, TFTP, 알림이 있어도 장비 목록이 보인다
        usb.IsChecked = true;
        await vm.StartAsync();
        await Task.Delay(3500);
        vm.ShowSample(ErrorCodes.RestoreFileInvalid,
            ["InvalidDataException: Invalid restore file: version", @"C:\ProgramData\SimpleDhcp\restore.json"],
            NoticeCodes.FirewallManual, ["sudo ufw allow in on eth0 to any port 67 proto udp"]);
        shell.Window.Width = 520;
        shell.Window.Height = 360;
        await Settle();
        Save(shell.Window, file("main-small"));
        shell.Window.Width = 640;
        shell.Window.Height = 760;
        await Stop();
        usb.IsChecked = false;
        Clear();

        shell.FailDemoTftp();
        Clear();
        shell.Window.Width = 640;
        await vm.StartAsync();
        await Task.Delay(1000);
        await Settle();
        Save(shell.Window, file("main-tftp-failed"));
        await Stop();
        settings.Tftp = false;
    }

    // 묶음 갱신과 배치, 첫 그리기가 끝날 시간을 준다
    private static async Task Settle()
    {
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static void Save(Window window, string path)
    {
        var size = window.ClientSize;
        using var bitmap = new RenderTargetBitmap(
            new PixelSize((int)(size.Width * Scale), (int)(size.Height * Scale)), new Vector(96 * Scale, 96 * Scale));
        bitmap.Render(window);
        bitmap.Save(path, new PngBitmapEncoderOptions());
        Console.WriteLine("Saved " + path);
    }
}
