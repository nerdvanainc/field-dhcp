using Avalonia.Controls;
using Avalonia.Interactivity;
using SimpleDhcp.App.ViewModels;

namespace SimpleDhcp.App.Views;

public partial class StaticCardPanel : UserControl
{
    public StaticCardPanel() => InitializeComponent();

    private async void Connect_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is DeviceCardViewModel card && TopLevel.GetTopLevel(this)?.DataContext is MainViewModel vm)
            await vm.ConnectAsync(card);
    }
}
