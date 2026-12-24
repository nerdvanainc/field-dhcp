using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Threading;
using SimpleDhcp.App.Services;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App;

internal static class Program
{
    public static AppOptions? Options { get; private set; }
    public static SingleInstance? Instance { get; private set; }
    /// <summary>시작이 끝났는지. 그 전의 화면 스레드 예외는 살리지 않는다.</summary>
    public static bool Started { get; set; }

    private static string? _crashLog;
    private static int _handled;

    [STAThread]
    public static int Main(string[] args)
    {
        // 권한 작업 프로세스는 화면, 단일 실행, 저장 파일을 건드리지 않는다
        if (args is ["--helper", ..]) return HelperHost.RunAsync(args).GetAwaiter().GetResult();
        return RunUi(args);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunUi(string[] args)
    {
        if (!AppOptions.TryParse(args, out var options))
        {
            Console.Error.WriteLine(AppOptions.Usage);
            return 2;
        }

        // --demo는 파일, 단일 실행, 오류 기록을 모두 쓰지 않는다
        if (!options.Demo)
        {
            var directory = AppPaths.DataDirectory;
            if (options.Quit)
                return SingleInstance.Send(directory, SingleInstance.Quit, TimeSpan.FromSeconds(2)) ? 0 : 1;

            InstallCrashLog(directory);
            Instance = SingleInstance.TryAcquire(directory);
            if (Instance is null)
                return SingleInstance.Send(directory, SingleInstance.Show, TimeSpan.FromSeconds(5)) ? 0 : 1;
        }

        Options = options;
        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception e)
        {
            Write("Main", e);
            Console.Error.WriteLine("Fatal: " + e.Message);
            return 1;
        }
        finally
        {
            Instance?.Dispose();
        }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();

    private static void InstallCrashLog(string directory)
    {
        _crashLog = AppPaths.CrashLogFile(directory);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Write("AppDomain.UnhandledException", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Write("TaskScheduler.UnobservedTaskException", e.Exception);
            e.SetObserved();
        };
    }

    public static void HookDispatcher()
    {
        if (_crashLog is null) return;
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Write("Dispatcher.UnhandledException", e.Exception);
            e.Handled = CrashLog.ShouldKeepAlive(Started, ++_handled);
        };
    }

    private static void Write(string source, Exception? e)
    {
        if (_crashLog is not null) CrashLog.Write(_crashLog, source, e, DateTimeOffset.Now);
    }
}
