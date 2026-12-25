using SimpleDhcp.App.ViewModels;
using SimpleDhcp.App.Views;

namespace SimpleDhcp.App;

internal static partial class Screenshots
{
    /// <summary>고정 IP 장비 찾기: 찾는 중, 찾은 카드, 연결된 카드, 못 찾음, 설정.</summary>
    private static async Task StaticAsync(AppShell shell, AdapterItem usb, Func<string, string> file)
    {
        var vm = shell.Model;
        void Clear()
        {
            foreach (var message in vm.Messages.ToList()) vm.Dismiss(message);
        }
        usb.IsChecked = false;
        vm.Data.Settings.TimeServer = false;
        Clear();
        foreach (var card in vm.Cards.OfType<DeviceCardViewModel>().ToList()) vm.Forget(card);
        shell.Window.Width = 640;
        shell.Window.Height = 760;

        await vm.StartAsync();
        await Settle();
        var pause = shell.PauseDemoFind();
        var find = vm.FindAsync();
        for (var i = 0; i < 100 && !vm.Cards.OfType<DeviceCardViewModel>().Any(c => c.IsStatic); i++) await Task.Delay(100);
        await Settle();
        Save(shell.Window, file("static-finding"));
        pause.TrySetResult();
        await find;
        // 부여가 늦게 와 순서가 섞이지 않게 잠시 기다린다
        await Task.Delay(3000);
        await Settle();
        var cards = vm.Cards.OfType<DeviceCardViewModel>().Where(c => c.IsStatic).ToList();
        if (cards.Count != 2) throw new InvalidOperationException("No static device was found");
        // 찾은 카드가 위에 보이게 DHCP 카드를 지운다
        foreach (var card in vm.Cards.OfType<DeviceCardViewModel>().Where(c => !c.IsStatic).ToList()) vm.Forget(card);
        await Settle();
        Save(shell.Window, file("static-found"));
        shell.Notices?.Hide();

        await vm.ConnectAsync(cards.Single(c => c.ShowConnect));
        await Task.Delay(3500);
        await Settle();
        Save(shell.Window, file("static-connected"));
        shell.Window.Width = 520;
        await Settle();
        Save(shell.Window, file("static-connected-narrow"));
        shell.Window.Width = 640;

        await vm.StopAsync();
        await Settle();
        foreach (var card in vm.Cards.OfType<DeviceCardViewModel>().ToList()) vm.Forget(card);
        Clear();
        // DHCP 장비가 없는 상태로 시작해 진단 줄의 단추까지 함께 찍는다
        shell.FailDemoFind();
        await vm.StartAsync();
        await vm.FindAsync();
        for (var i = 0; i < 400 && !vm.Advices.Any(a => a.ShowFind); i++) await Task.Delay(100);
        if (!vm.Advices.Any(a => a.ShowFind)) throw new InvalidOperationException("No advice appeared");
        await Settle();
        Save(shell.Window, file("static-notfound"));
        await vm.StopAsync();
        await Settle();

        var confirm = ThemedDialog.ForConfirm(new ConfirmRequest(vm.L.Get("static_confirm_title"),
            vm.L.Format("confirm_adapter", "Ethernet") + "\n\n" + vm.L.Get("static_confirm"), vm.L.Get("static_confirm_risk"),
            vm.L.ConfirmContinue, vm.L.Cancel));
        confirm.Show();
        await Settle();
        Save(confirm, file("static-confirm"));
        confirm.Close();

        var settings = new SettingsWindow(new SettingsViewModel(vm)) { Width = 420, Height = 1600 };
        settings.Show();
        var model = (SettingsViewModel)settings.DataContext!;
        await Settle();
        Save(settings, file("settings-static"));
        model.Subnets = "192.168.0.0/24\n192.168.1.5/24";
        model.Save();
        await Settle();
        Save(settings, file("settings-static-error"));
        settings.Close();
    }
}
