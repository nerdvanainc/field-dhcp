using SimpleDhcp.Core.Text;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.ViewModels;

public enum MessageKind { Error, Notice, App }

/// <summary>화면 위쪽에 쌓이는 한 줄. 언어를 바꾸면 코드에서 다시 만든다.</summary>
public sealed class MessageViewModel : ObservableObject
{
    private readonly IReadOnlyList<string> _args;
    private readonly MessageKind _kind;

    private string _source = "";
    private bool _onRow;

    public MessageViewModel(MessageKind kind, string code, IReadOnlyList<string> args, UiText l, string? adapterId = null)
    {
        AdapterId = adapterId;
        _kind = kind;
        _args = args;
        Code = code;
        L = l;
        Apply(l);
    }

    public string Code { get; }
    /// <summary>어댑터와 관계없는 것은 null.</summary>
    public string? AdapterId { get; }
    /// <summary>어느 어댑터인지 밝혀야 할 때의 이름. 아니면 빈 문자열.</summary>
    public string Source
    {
        get => _source;
        internal set
        {
            if (!Set(ref _source, value)) return;
            Raise(nameof(HasSource));
            Raise(nameof(Heading));
        }
    }
    public bool HasSource => Source.Length > 0;
    /// <summary>어댑터 줄에 이미 보인다.</summary>
    public bool OnRow { get => _onRow; internal set => Set(ref _onRow, value); }
    public string Heading => HasSource ? Source + ": " + Text : Text;
    public UiText L { get; private set; }
    public bool IsError => _kind == MessageKind.Error;
    public string Text { get; private set; } = "";
    public string Detail { get; private set; } = "";
    public bool HasDetail => Detail.Length > 0;
    /// <summary>복사할 만한 것(방화벽 명령, 복원 파일 경로).</summary>
    public string CopyText { get; private set; } = "";
    public bool CanCopy => CopyText.Length > 0;

    public void Apply(UiText l)
    {
        L = l;
        var (text, detail) = _kind switch
        {
            MessageKind.Error => CodeText.Error(Code, _args, l.Language),
            MessageKind.Notice => CodeText.Notice(Code, _args, l.Language),
            _ => (string.Format(System.Globalization.CultureInfo.InvariantCulture, Strings.Get(Code, l.Language),
                _args.Count > 0 ? _args[0] : ""), null),
        };
        Text = text;
        Detail = detail ?? "";
        CopyText = Code == NoticeCodes.FirewallManual && _args.Count > 0 ? _args[0]
            : Code == ErrorCodes.RestoreFileInvalid && _args.Count > 1 ? _args[1] : "";
        Raise("");
    }
}
