using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using SimpleDhcp.App.ViewModels;

namespace SimpleDhcp.App.Views;

/// <summary>
/// 화면 오른쪽 아래에 부여와 오류를 잠깐 보여 준다. OS 알림은 플랫폼마다 등록 절차가 달라 직접 그린다.
/// 포커스를 가져가지 않아 다른 창에 입력하던 글이 끊기지 않는다.
/// </summary>
public sealed class NoticeWindow : Window
{
    private const int MaxItems = 4;
    private const double EdgeGap = 12;
    public static readonly TimeSpan ShowFor = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan ErrorShowFor = TimeSpan.FromSeconds(30);

    private readonly StackPanel _items = new() { Margin = new Thickness(0, 4) };
    private readonly Dictionary<Control, DispatcherTimer> _timers = new();

    public NoticeWindow()
    {
        WindowDecorations = WindowDecorations.None;
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        CanResize = false;
        Width = 340;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Content = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x40, 0x4A)), BorderThickness = new Thickness(1), Child = _items,
        };
        SizeChanged += (_, _) => Place();
        Opened += (_, _) => Place();
    }

    /// <summary>알림을 눌렀을 때.</summary>
    public event Action<DeviceAlert>? Clicked;

    internal int Count => _items.Children.Count;

    public void Add(DeviceAlert alert)
    {
        while (_items.Children.Count >= MaxItems) Remove(_items.Children[^1]);
        var item = Create(alert);
        _items.Children.Insert(0, item);
        var timer = new DispatcherTimer { Interval = alert.IsError ? ErrorShowFor : ShowFor };
        timer.Tick += (_, _) => Remove(item);
        _timers[item] = timer;
        timer.Start();
        if (!IsVisible) Show();
        Place();
    }

    private Border Create(DeviceAlert alert)
    {
        var dot = new Ellipse
        {
            Width = 8, Height = 8, Margin = new Thickness(0, 6, 9, 0), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Fill = new SolidColorBrush(Color.Parse(alert.IsError ? "#F0867A" : "#2FBF8F")),
        };
        var body = new StackPanel
        {
            Children = { new TextBlock { Text = alert.Title, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis } },
        };
        // 오류 문구는 길어서 여러 줄로 보인다
        body.Children.Add(new TextBlock { Text = alert.Text, TextWrapping = TextWrapping.Wrap });
        if (alert.Detail.Length > 0)
        {
            var detail = new TextBlock { Text = alert.Detail, TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis };
            detail.Classes.Add("muted");
            detail.Classes.Add("small");
            body.Children.Add(detail);
        }
        Grid.SetColumn(body, 1);
        var card = new Border
        {
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { dot, body } },
        };
        card.Classes.Add("card");
        card.PointerPressed += (_, e) =>
        {
            var open = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed;
            Remove(card);
            if (open) Clicked?.Invoke(alert);
        };
        return card;
    }

    private void Remove(Control item)
    {
        if (!_timers.Remove(item, out var timer)) return;
        timer.Stop();
        _items.Children.Remove(item);
        if (_items.Children.Count == 0) Hide();
    }

    private void Place()
    {
        if (Screens.Primary is not { } screen) return;
        var area = screen.WorkingArea;
        var size = PixelSize.FromSize(ClientSize, screen.Scaling);
        var gap = (int)(EdgeGap * screen.Scaling);
        Position = new PixelPoint(area.Right - size.Width - gap, area.Bottom - size.Height - gap);
    }

    public void CloseForExit()
    {
        foreach (var timer in _timers.Values) timer.Stop();
        _timers.Clear();
        Close();
    }
}
