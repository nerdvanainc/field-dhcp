using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using SimpleDhcp.App.ViewModels;

namespace SimpleDhcp.App.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _vm;

    /// <summary>XAML 도구용. 실행에는 쓰지 않는다.</summary>
    public SettingsWindow() => throw new NotSupportedException();

    public SettingsWindow(SettingsViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
    }

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        var index = _vm.LanguageIndex;
        _vm.Save();
        // 언어 목록이 바뀌면 선택 상자가 선택을 잃는다
        LanguageBox.SelectedIndex = index;
    }

    private async void Website_Click(object? sender, RoutedEventArgs e) => await _vm.OpenWebsiteAsync();
    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
    private void Add_Click(object? sender, RoutedEventArgs e) => _vm.AddReservation();
    private void Listen_Click(object? sender, RoutedEventArgs e) => _vm.TestSound();

    private void Remove_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as StyledElement)?.DataContext is ReservationRow row) _vm.RemoveReservation(row);
    }
}
