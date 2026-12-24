using System.ComponentModel;
using Avalonia.Controls;
using SimpleDhcp.App.ViewModels;
using SimpleDhcp.Core;

namespace SimpleDhcp.App.Views;

/// <summary>장비(MAC)마다 PING 창 하나. 다시 열면 있는 창을 앞으로 가져온다.</summary>
public sealed class PingWindows
{
    private readonly MainViewModel _main;
    private readonly IPinger _pinger;
    private readonly TimeProvider _time;
    private readonly Action<Action> _post;
    private readonly Dictionary<MacAddress, PingWindow> _open = new();

    public PingWindows(MainViewModel main, IPinger pinger, TimeProvider time, Action<Action> post)
    {
        _main = main;
        _pinger = pinger;
        _time = time;
        _post = post;
        main.PropertyChanged += OnMainChanged;
    }

    public PingWindow Open(DeviceCardViewModel card)
    {
        if (_open.TryGetValue(card.Mac, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }
        var mac = card.Mac;
        var window = new PingWindow(Create(card))
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
        };
        // 여러 창이 정확히 겹치지 않게 조금씩 옮긴다
        window.Opened += (_, _) => window.Position += new Avalonia.PixelVector(_open.Count % 8 * 28, _open.Count % 8 * 28);
        window.Closed += (_, _) => _open.Remove(mac);
        _open[mac] = window;
        window.Show();
        window.ViewModel.Start();
        return window;
    }

    internal PingViewModel Create(DeviceCardViewModel card)
    {
        var mac = card.Mac;
        // 카드를 지운 뒤에도 창은 마지막으로 알던 값을 쓴다
        DeviceCardViewModel Current() => _main.Cards.OfType<DeviceCardViewModel>().FirstOrDefault(c => c.Mac == mac) ?? card;
        return new PingViewModel(_pinger, () => Current().Address,
            () => Current() is var c && c.Alias.Length > 0 ? c.Alias : c.HasHostName ? c.HostName : c.MacText,
            () => _main.Language, _time, _post);
    }

    public void CloseAll()
    {
        foreach (var window in _open.Values.ToList()) window.Close();
    }

    private void OnMainChanged(object? sender, PropertyChangedEventArgs e)
    {
        foreach (var window in _open.Values)
            if (window.ViewModel.Language != _main.Language) window.ViewModel.ApplyLanguage();
    }
}
