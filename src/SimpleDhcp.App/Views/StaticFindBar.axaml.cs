using Avalonia.Controls;
using Avalonia.Interactivity;
using SimpleDhcp.App.ViewModels;

namespace SimpleDhcp.App.Views;

public partial class StaticFindBar : UserControl
{
    public StaticFindBar() => InitializeComponent();

    private async void Find_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (vm.IsFinding) vm.CancelFind();
        else await vm.FindAsync();
    }

    private void Dismiss_Click(object? sender, RoutedEventArgs e) => (DataContext as MainViewModel)?.DismissFindResult();
}
