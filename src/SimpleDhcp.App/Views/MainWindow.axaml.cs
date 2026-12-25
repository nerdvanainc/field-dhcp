using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SimpleDhcp.App.Services;
using SimpleDhcp.App.ViewModels;

namespace SimpleDhcp.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _boundsTimer;
    private bool _allowClose;

    /// <summary>XAML 도구용. 실행에는 쓰지 않는다.</summary>
    public MainWindow() => throw new NotSupportedException();

    public MainWindow(MainViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
        vm.SetClipboard = text => Clipboard is { } clipboard
            ? clipboard.SetTextAsync(text)
            : Task.FromException(new InvalidOperationException("No clipboard"));
        vm.OpenUri = uri => Launcher.LaunchUriAsync(uri);
        vm.PickExportFile = PickExportFileAsync;
        ApplyBounds();

        // 창을 옮기거나 키울 때마다 저장하지 않고 잠시 모았다가 저장한다
        _boundsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _boundsTimer.Tick += (_, _) => { _boundsTimer.Stop(); SaveBounds(); };
        PositionChanged += (_, _) => RestartBoundsTimer();
        SizeChanged += (_, _) => RestartBoundsTimer();

        // 빈 곳을 눌러도 포커스가 옮겨 가지 않을 수 있어 편집 확정을 직접 한다
        AddHandler(PointerPressedEvent, OnAnyPointerPressed, RoutingStrategies.Tunnel);
    }

    /// <summary>사용자가 창을 닫으려 한다. 실제로 닫을지는 종료 흐름이 정한다.</summary>
    public event Action? CloseRequested;
    public event Action? SettingsRequested;
    public event Action<DeviceCardViewModel>? PingRequested;
    /// <summary>창 위치와 크기가 바뀌었다.</summary>
    public event Action? BoundsChanged;

    private async Task<Stream?> PickExportFileAsync(string name)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = _vm.L.ExportTitle,
            SuggestedFileName = name,
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }],
        });
        if (file is null) return null;
        var stream = await file.OpenWriteAsync();
        // 더 긴 파일을 덮어쓸 때 뒤가 남지 않게 한다
        if (stream.CanSeek) stream.SetLength(0);
        return stream;
    }

    public void ShowExiting() => ExitOverlay.IsVisible = true;

    private void ApplyBounds()
    {
        var screens = Screens.All.OrderByDescending(s => s.IsPrimary)
            .Select(s => new ScreenArea(s.WorkingArea, s.Scaling)).ToList();
        var s = _vm.Data.Settings;
        var bounds = WindowPlacement.Resolve(s.Left, s.Top, s.Width, s.Height, screens);
        Width = bounds.Width;
        Height = bounds.Height;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = bounds.Position;
    }

    private void RestartBoundsTimer()
    {
        _boundsTimer.Stop();
        _boundsTimer.Start();
    }

    private void SaveBounds()
    {
        // 숨김이나 최소화, 최대화 상태의 좌표는 저장하지 않는다
        if (!IsVisible || WindowState != WindowState.Normal) return;
        var s = _vm.Data.Settings;
        if (s.Left == Position.X && s.Top == Position.Y && s.Width == ClientSize.Width && s.Height == ClientSize.Height) return;
        (s.Left, s.Top, s.Width, s.Height) = (Position.X, Position.Y, ClientSize.Width, ClientSize.Height);
        BoundsChanged?.Invoke();
    }

    public void BringToFront()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Topmost = true;
        Topmost = false;
        Activate();
    }

    public void CloseForExit()
    {
        _vm.CommitPendingEdit();
        SaveBounds();
        _boundsTimer.Stop();
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // OS 종료는 막지 않는다
        if (!_allowClose && e.CloseReason is not (WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown))
        {
            e.Cancel = true;
            _vm.CommitPendingEdit();
            SaveBounds();
            CloseRequested?.Invoke();
        }
        base.OnClosing(e);
    }

    private static DeviceCardViewModel? Card(object? sender) => (sender as StyledElement)?.DataContext as DeviceCardViewModel;

    private async void Start_Click(object? sender, RoutedEventArgs e) => await _vm.StartAsync();
    private async void Stop_Click(object? sender, RoutedEventArgs e) => await _vm.StopAsync();
    private async void Restore_Click(object? sender, RoutedEventArgs e) => await _vm.RestoreAsync();
    private async void Retry_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as StyledElement)?.DataContext is AdapterItem row) await _vm.RetryAsync(row);
    }

    private void Transfers_Click(object? sender, RoutedEventArgs e) => _vm.TransfersExpanded = !_vm.TransfersExpanded;

    private async void AdviceFind_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as StyledElement)?.DataContext is AdviceItem advice) await _vm.FindAsync(advice.AdapterId);
    }

    private void Virtual_Click(object? sender, RoutedEventArgs e) => _vm.ShowVirtual = !_vm.ShowVirtual;

    private void Settings_Click(object? sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    private async void Export_Click(object? sender, RoutedEventArgs e)
    {
        try { await _vm.ExportAsync(); }
        catch (Exception x) { System.Diagnostics.Trace.TraceWarning("Cannot export: {0}", x.Message); }
    }

    private async void CopyCommand_Click(object? sender, RoutedEventArgs e)
    {
        // 하위 항목의 Click이 위 메뉴로 올라온다
        if (Card(sender) is { } card && (e.Source as StyledElement)?.DataContext is string command)
            await _vm.CopyCommandAsync(card, command);
    }

    private async void CopyMessage_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as StyledElement)?.DataContext is MessageViewModel m) await _vm.CopyTextAsync(m.CopyText);
    }

    private void Dismiss_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as StyledElement)?.DataContext is MessageViewModel m) _vm.Dismiss(m);
    }

    private async void CopyIp_Click(object? sender, RoutedEventArgs e)
    {
        if (Card(sender) is { } card) await _vm.CopyIpAsync(card);
    }

    private async void CopyMac_Click(object? sender, RoutedEventArgs e)
    {
        if (Card(sender) is { } card) await _vm.CopyMacAsync(card);
    }

    private async void CopyHost_Click(object? sender, RoutedEventArgs e)
    {
        if (Card(sender) is { } card) await _vm.CopyHostAsync(card);
    }

    private async void Service_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: ServiceViewModel service } control) return;
        var card = control.GetVisualAncestors().OfType<Control>().Select(c => c.DataContext).OfType<DeviceCardViewModel>().FirstOrDefault();
        if (card is null) return;
        try { await _vm.UseServiceAsync(card, service); }
        catch (Exception x) { System.Diagnostics.Trace.TraceWarning("Cannot open the service: {0}", x.Message); }
    }

    private async void FullScan_Click(object? sender, RoutedEventArgs e)
    {
        if (Card(sender) is { } card) await _vm.FullScanAsync(card);
    }

    private void CancelScan_Click(object? sender, RoutedEventArgs e)
    {
        if (Card(sender) is { } card) _vm.CancelFullScan(card);
    }

    private async void Recheck_Click(object? sender, RoutedEventArgs e)
    {
        if (Card(sender) is { } card) await _vm.RecheckAsync(card);
    }

    private async void Reserve_Click(object? sender, RoutedEventArgs e)
    {
        if (Card(sender) is { } card) await _vm.ToggleReservationAsync(card);
    }

    private void Forget_Click(object? sender, RoutedEventArgs e)
    {
        if (Card(sender) is { } card) _vm.Forget(card);
    }

    private void Ping_Click(object? sender, RoutedEventArgs e)
    {
        if (Card(sender) is { } card) PingRequested?.Invoke(card);
    }

    private void More_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.GetVisualAncestors().OfType<Border>().FirstOrDefault(b => b.ContextMenu is not null) is { } card)
            card.ContextMenu!.Open(card);
    }

    private void EditAlias_Click(object? sender, RoutedEventArgs e)
    {
        if (Card(sender) is not { } card) return;
        // 메뉴가 닫히며 포커스를 되돌리면 편집이 바로 끝나므로 그 뒤에 시작한다
        Dispatcher.UIThread.Post(() => _vm.BeginEdit(card), DispatcherPriority.Background);
    }

    private void Alias_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left || Card(sender) is not { IsEditing: false } card) return;
        _vm.BeginEdit(card);
        e.Handled = true;
    }

    private void AliasBox_PropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != IsVisibleProperty || sender is not TextBox { IsVisible: true } box) return;
        // 보이게 된 직후에는 아직 배치 전이라 포커스를 받지 못한다
        Dispatcher.UIThread.Post(() =>
        {
            box.Focus();
            box.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void AliasBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Card(sender) is not { } card) return;
        if (e.Key == Key.Enter) _vm.CommitEdit(card);
        else if (e.Key == Key.Escape) _vm.CancelEdit(card);
        else return;
        e.Handled = true;
    }

    private void AliasBox_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box || Card(box) is not { } card) return;
        // 입력칸 자체의 우클릭 메뉴로 옮겨 간 것은 편집 끝이 아니다
        if (box.ContextFlyout is { IsOpen: true } || box.ContextMenu is { IsOpen: true }) return;
        _vm.CommitEdit(card);
    }

    private void OnAnyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual source && source.GetSelfAndVisualAncestors().OfType<TextBox>().Any()) return;
        _vm.CommitPendingEdit();
    }
}
