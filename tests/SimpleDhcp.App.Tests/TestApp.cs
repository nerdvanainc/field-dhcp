using Avalonia;
using Avalonia.Headless;
using SimpleDhcp.App.Tests;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]

namespace SimpleDhcp.App.Tests;

public static class TestAppBuilder
{
    // 데스크톱 수명 주기가 아니므로 App은 테마만 올리고 창이나 서버를 만들지 않는다
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<SimpleDhcp.App.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}
