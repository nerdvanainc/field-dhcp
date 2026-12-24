using Avalonia.Controls;
using Avalonia.Interactivity;
using SimpleDhcp.App.ViewModels;

namespace SimpleDhcp.App.Views;

public partial class PingWindow : Window
{
    /// <summary>XAML 도구용. 실행에는 쓰지 않는다.</summary>
    public PingWindow() => throw new NotSupportedException();

    public PingWindow(PingViewModel vm)
    {
        ViewModel = vm;
        InitializeComponent();
        DataContext = vm;
        Closed += (_, _) => vm.Dispose();
    }

    public PingViewModel ViewModel { get; }

    private void Toggle_Click(object? sender, RoutedEventArgs e) => ViewModel.Toggle();
    private void Reset_Click(object? sender, RoutedEventArgs e) => ViewModel.Reset();
}
