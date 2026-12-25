using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Threading;
using SimpleDhcp.App.Demo;
using SimpleDhcp.App.Services;
using SimpleDhcp.App.ViewModels;
using SimpleDhcp.App.Views;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Storage;
using SimpleDhcp.Core.Vendors;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App;

/// <summary>실제 구현 또는 데모 구현을 골라 화면과 연결하고, 끝낼 때 정리한다.</summary>
internal sealed class AppShell
{
    // Windows는 약 5초 넘게 답이 없는 프로그램을 강제로 끝낼 수 있다
    private static readonly TimeSpan OsShutdownLimit = TimeSpan.FromSeconds(4);

    private readonly Avalonia.Application _app;
    private readonly IClassicDesktopStyleApplicationLifetime _lifetime;
    private readonly AppOptions _options;
    private readonly SingleInstance? _instance;
    private readonly List<IDisposable> _owned = new();

    private readonly TaskCompletionSource _demoGrant = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IServerControl _control = null!;
    private MainViewModel _vm = null!;
    private MainWindow _window = null!;
    private PingWindows _pings = null!;
    private IPinger _pinger = null!;
    private ExitFlow _exit = null!;
    private DataSaver? _saver;
    private SettingsWindow? _settings;
    private NoticeWindow? _notices;
    private TrayIcon? _tray;
    private PosixSignalRegistration? _terminate;
    private bool _finished;

    public AppShell(Avalonia.Application app, IClassicDesktopStyleApplicationLifetime lifetime, AppOptions options,
        SingleInstance? instance)
    {
        _app = app;
        _lifetime = lifetime;
        _options = options;
        _instance = instance;
    }

    private static void Post(Action action) => Dispatcher.UIThread.Post(action);

    public void Start()
    {
        _lifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var time = TimeProvider.System;
        if (_options.Demo) ComposeDemo(time);
        else Compose(time);

        _window = new MainWindow(_vm);
        _pings = new PingWindows(_vm, _pinger, time, Post);
        _exit = new ExitFlow(() => _vm.IsActive, AskCloseAsync,
            // 권한 프로세스가 되돌리기를 마칠 때까지 화면 스레드를 막지 않고 기다린다
            () => Task.Run(async () =>
            {
                // 전송을 먼저 끊어 임시 파일을 지운다
                await _vm.StopTransfersAsync();
                await _control.DisposeAsync();
            }), time, _window.Hide, Finish);
        _exit.ExitStarted += () =>
        {
            _pings.CloseAll();
            _settings?.Close();
            _window.BringToFront();
            _window.ShowExiting();
        };
        _window.CloseRequested += () => _ = _exit.CloseRequestedAsync();
        _window.SettingsRequested += OpenSettings;
        _window.PingRequested += card => _pings.Open(card);
        _window.BoundsChanged += () => _saver?.MarkDirty();
        _vm.DataChanged += () => _saver?.MarkDirty();
        _vm.Alert += ShowAlert;
        _vm.Confirm = request =>
        {
            _window.BringToFront();
            return ThemedDialog.ConfirmAsync(_window, request);
        };
        // OS의 로그오프와 종료. 창 처리보다 먼저 되돌리기를 시도한다
        _lifetime.ShutdownRequested += (_, _) => RestoreBeforeOsShutdown();

        if (_options.ScreenshotFolder is { } folder)
        {
            _window.Show();
            _ = Screenshots.RunAsync(this, folder);
            return;
        }

        CreateTray();
        _window.Show();
        Dispatcher.UIThread.Post(() => _ = StartRuntimeAsync(), DispatcherPriority.Loaded);
    }

    private void ComposeDemo(TimeProvider time)
    {
        var language = Core.Text.Strings.ResolveLanguage(_options.Language, CultureInfo.CurrentUICulture);
        var data = DemoData.Create(time.GetUtcNow(), language);
        var screenshot = _options.ScreenshotFolder is not null;
        var step = TimeSpan.FromMilliseconds(screenshot ? 50 : 600);
        // 데모 첫 부여 전에 "OFFER에 답이 없음" 안내가 뜰 만큼 기다린다. 캡처는 화면을 찍은 뒤에 풀어 준다
        _control = new DemoControl(time, step, screenshot
            ? cancel => _demoGrant.Task.WaitAsync(cancel)
            : cancel => Task.Delay(TimeSpan.FromSeconds(13), time, cancel));
        _pinger = new DemoPinger();
        _vm = new MainViewModel(data, new MainDependencies(_control, new DemoAdapters(), new DemoRestore(),
            new DemoScan(step), VendorDatabase.LoadEmbedded(), time, Post,
            screenshot ? null : PlatformServices.CreateNoticeSound(Sound())), CultureInfo.CurrentUICulture);
        // 데모는 터미널을 띄우지 않고 접속 명령을 복사한다
    }

    private void Compose(TimeProvider time)
    {
        var store = new JsonStore(AppPaths.DataFile(AppPaths.DataDirectory));
        var data = store.Load();
        var adapters = PlatformServices.CreateAdapterProvider();
        _owned.Add(adapters);
        _control = PlatformServices.CreateServerControl();
        _pinger = PlatformServices.CreatePinger();
        _vm = new MainViewModel(data, new MainDependencies(_control, adapters, PlatformServices.CreateRestoreStore(),
            new TcpPortScan(), VendorDatabase.LoadEmbedded(), time, Post, PlatformServices.CreateNoticeSound(Sound()),
            SystemTerminal.Create()), CultureInfo.CurrentUICulture);
        _saver = new DataSaver(data.Clone, store.Save, ok =>
        {
            if (!ok && !_finished && !store.LastLoadFailed) _vm.Report("app.save-failed");
        }, time, Post);
        if (store.LastLoadRecovered) _vm.Report("app.data-recovered");
        if (store.LastLoadFailed) _vm.Report("app.data-failed");
    }

    private static byte[] Sound()
    {
        using var stream = typeof(AppShell).Assembly.GetManifestResourceStream("notice.wav")
            ?? throw new InvalidOperationException("Embedded notification sound is missing");
        var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private async Task StartRuntimeAsync()
    {
        if (_finished) return;
        _instance?.Listen(command => Post(() =>
        {
            if (command == SingleInstance.Quit) _ = _exit.ExitAsync();
            else ShowMain();
        }));
        try
        {
            _terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                Post(() => _ = _exit.ExitAsync());
            });
        }
        catch (PlatformNotSupportedException) { }
        Program.Started = true;
        await _vm.RefreshAdaptersAsync();
        if (_options.Demo) await _vm.StartAsync();
        else await _vm.CheckRestoreAsync();
    }

    private Task<CloseChoice> AskCloseAsync()
    {
        _window.BringToFront();
        return ThemedDialog.AskCloseAsync(_window, _vm.L);
    }

    private void CreateTray()
    {
        using var stream = AssetLoader.Open(new Uri("avares://SimpleDhcp/Assets/icon.ico"));
        var open = new NativeMenuItem();
        var toggle = new NativeMenuItem();
        var exit = new NativeMenuItem();
        open.Click += (_, _) => ShowMain();
        toggle.Click += (_, _) =>
        {
            if (_vm.CanStop) _ = _vm.StopAsync();
            else if (_vm.CanStart) _ = _vm.StartAsync();
        };
        exit.Click += (_, _) => _ = _exit.ExitAsync();
        _tray = new TrayIcon
        {
            Icon = new WindowIcon(stream),
            Menu = new NativeMenu { Items = { open, toggle, new NativeMenuItemSeparator(), exit } },
        };
        _tray.Clicked += (_, _) => ShowMain();

        void Apply()
        {
            open.Header = _vm.L.TrayOpen;
            toggle.Header = _vm.CanStop ? _vm.L.Stop : _vm.L.Start;
            toggle.IsEnabled = _vm.CanStop || _vm.CanStart;
            exit.Header = _vm.L.TrayExit;
            _tray.ToolTipText = _vm.L.AppName + " - " + _vm.StateText;
        }
        Apply();
        _vm.PropertyChanged += (_, _) => Apply();
        TrayIcon.SetIcons(_app, [_tray]);
    }

    private void ShowMain()
    {
        if (!_finished) _window.BringToFront();
    }

    private void ShowAlert(DeviceAlert alert)
    {
        if (_finished || _exit.IsExiting) return;
        if (_notices is null)
        {
            _notices = new NoticeWindow { Title = _vm.L.AppName };
            _notices.Clicked += clicked =>
            {
                if (clicked.CopyText is { } text) _ = _vm.CopyTextAsync(text);
                ShowMain();
            };
        }
        _notices.Add(alert);
    }

    private void OpenSettings()
    {
        if (_finished || _exit.IsExiting) return;
        if (_settings is null)
        {
            _settings = new SettingsWindow(new SettingsViewModel(_vm));
            _settings.Closed += (_, _) => _settings = null;
        }
        _settings.Show(_window);
        _settings.Activate();
    }

    private void RestoreBeforeOsShutdown()
    {
        if (_finished || _exit.IsExiting) return;
        // 여기서 돌아가면 프로세스가 곧 끝날 수 있어 막고 기다린다.
        // 로그오프가 취소되면 계속 써야 하므로 Dispose가 아니라 중지만 한다
        try
        {
            if (!Task.Run(() => Task.WhenAll(_vm.StopTransfersAsync(), _control.StopAsync())).Wait(OsShutdownLimit))
                Trace.TraceWarning("Restore did not finish before shutdown");
        }
        catch (AggregateException e)
        {
            Trace.TraceWarning("Restore before shutdown failed: {0}", e.InnerException?.Message);
        }
        _saver?.Flush();
    }

    private void Finish()
    {
        if (_finished) return;
        Cleanup();
        _lifetime.Shutdown();
    }

    private void Cleanup()
    {
        _finished = true;
        _pings.CloseAll();
        _settings?.Close();
        _notices?.CloseForExit();
        _window.CloseForExit();
        _saver?.Flush();
        _vm.Dispose();
        _tray?.Dispose();
        _terminate?.Dispose();
        foreach (var item in _owned) item.Dispose();
    }

    // ---- 화면 캡처 ----

    internal MainViewModel Model => _vm;
    internal MainWindow Window => _window;
    internal PingViewModel CreatePing(DeviceCardViewModel card) => _pings.Create(card);

    /// <summary>캡처에서 진단 안내를 찍은 뒤 데모 장비에 IP를 주기 시작한다.</summary>
    internal void ReleaseDemoGrants() => _demoGrant.TrySetResult();

    internal void FailDemoAdapter(string id) => ((DemoControl)_control).Failing.Add(id);

    internal void FailDemoFind()
    {
        var demo = (DemoControl)_control;
        demo.FindNothing = true;
        demo.NoDevices = true;
    }

    /// <summary>데모의 훑기를 도중에 멈춰 둔다. 돌려준 것을 끝내면 이어진다.</summary>
    internal TaskCompletionSource PauseDemoFind()
    {
        var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((DemoControl)_control).FindPause = pause.Task;
        return pause;
    }

    internal void FailDemoTimeRestart() => ((DemoControl)_control).FailTimeRestart = true;

    internal void FailDemoTftp() => ((DemoControl)_control).FailTftp = true;

    internal void ShowNoticeSample(DeviceAlert alert) => ShowAlert(alert);
    internal NoticeWindow? Notices => _notices;

    internal void CloseForScreenshot(int exitCode)
    {
        Cleanup();
        _lifetime.Shutdown(exitCode);
    }
}
