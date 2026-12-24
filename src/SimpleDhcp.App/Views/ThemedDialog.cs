using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SimpleDhcp.App.ViewModels;

namespace SimpleDhcp.App.Views;

/// <summary>확인 창. 기본 단추와 Esc는 언제나 "취소"라서 갑자기 떠도 Enter로 진행되지 않는다.</summary>
public sealed class ThemedDialog : Window
{
    private readonly Button _cancel;

    private ThemedDialog(string title, IEnumerable<Control> body, IEnumerable<(string Name, string Text, object Result)> actions,
        string cancelText, object cancelResult)
    {
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        _cancel = Button("CancelButton", cancelText, cancelResult);
        _cancel.IsCancel = true;
        _cancel.IsDefault = true;
        // Enter가 누를 단추를 눈에 보이게 한다
        _cancel.Classes.Add("primary");
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var (name, text, result) in actions) buttons.Children.Add(Button(name, text, result));
        buttons.Children.Add(_cancel);
        var panel = new StackPanel { Margin = new Thickness(20, 18, 20, 16), Spacing = 14 };
        panel.Children.AddRange(body);
        panel.Children.Add(buttons);
        Content = panel;
        Opened += (_, _) => _cancel.Focus();
    }

    private Button Button(string name, string text, object result)
    {
        var button = new Button
        {
            Name = name, Content = text, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        button.Click += (_, _) => Close(result);
        return button;
    }

    private static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    public static ThemedDialog ForConfirm(ConfirmRequest request)
    {
        var risk = Text(request.Risk);
        risk.Foreground = new SolidColorBrush(Color.Parse("#E0A93B"));
        return new ThemedDialog(request.Title, [Text(request.Message), risk],
            [("ContinueButton", request.Continue, true)], request.Cancel, false);
    }

    public static ThemedDialog ForClose(UiText l)
        => new(l.CloseTitle, [Text(l.CloseMessage)],
            [("StopButton", l.CloseStop, CloseChoice.StopAndExit), ("TrayButton", l.CloseTray, CloseChoice.ToTray)],
            l.Cancel, CloseChoice.Cancel);

    public static Task<bool> ConfirmAsync(Window owner, ConfirmRequest request) => Show<bool>(owner, ForConfirm(request));

    public static async Task<CloseChoice> AskCloseAsync(Window owner, UiText l)
    {
        // 창의 닫기 단추로 닫으면 결과가 없다
        var result = await Show<object?>(owner, ForClose(l));
        return result as CloseChoice? ?? CloseChoice.Cancel;
    }

    private static Task<T> Show<T>(Window owner, ThemedDialog dialog)
    {
        dialog.Icon = owner.Icon;
        dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        return dialog.ShowDialog<T>(owner);
    }
}
