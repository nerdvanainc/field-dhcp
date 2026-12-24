using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace SimpleDhcp.App;

public partial class App : Avalonia.Application
{
    private AppShell? _shell;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // 화면 시험(Headless)에서는 옵션이 없고 테마만 쓴다
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && Program.Options is { } options)
        {
            Program.HookDispatcher();
            _shell = new AppShell(this, desktop, options, Program.Instance);
            _shell.Start();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
