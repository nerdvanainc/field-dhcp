using System.Globalization;
using SimpleDhcp.Core.Tftp;

namespace SimpleDhcp.App.ViewModels;

/// <summary>최근 전송 목록의 한 줄. 저장하지 않는다.</summary>
public sealed class TransferItem : ObservableObject
{
    private const int MaxName = 200;
    private TftpTransferEvent _last;

    internal TransferItem((string Adapter, int Session, long Id) key, TftpTransferEvent e, UiText l)
    {
        Key = key;
        _last = e;
        L = l;
    }

    internal (string Adapter, int Session, long Id) Key { get; }
    public UiText L { get; private set; }
    /// <summary>"별명 또는 호스트 이름 (IP)". 모르면 IP.</summary>
    public string Device { get; internal set; } = "";
    public string File => Core.Text.DeviceText.Clean(_last.FileName, MaxName);
    public string Direction => _last.IsWrite ? L.Get("tftp_receive") : L.Get("tftp_send");
    internal bool Finished => _last.State is TftpTransferState.Completed or TftpTransferState.Failed;
    public bool IsError => _last.State == TftpTransferState.Failed;
    public bool HasPercent => _last.TotalBytes is not null && !IsError;
    public double Percent => _last.State == TftpTransferState.Completed ? 100
        : _last.TotalBytes is > 0 and var total ? Math.Min(100, 100d * _last.Bytes / total) : 0;

    public string ProgressText => _last.TotalBytes is { } total && _last.State != TftpTransferState.Completed && !(IsError && _last.Bytes == 0)
        ? string.Create(CultureInfo.InvariantCulture, $"{(int)Percent}% ({Size(_last.Bytes)} / {Size(total)})")
        : IsError && _last.Bytes == 0 ? "" : Size(_last.Bytes);

    /// <summary>시작부터의 평균 속도.</summary>
    public string SpeedText => _last.Bytes > 0 && _last.Elapsed > TimeSpan.Zero
        ? Size((long)(_last.Bytes / _last.Elapsed.TotalSeconds)) + "/s" : "";

    public string Result => _last.State switch
    {
        TftpTransferState.Completed => L.Get("tftp_done"),
        TftpTransferState.Failed => L.Format("tftp_failed", Reason()),
        _ => L.Get("tftp_running"),
    };

    private string Reason()
    {
        var key = "tftp." + _last.ErrorCode;
        if (!Core.Text.Strings.Keys.Contains(key)) return _last.ErrorCode ?? "";
        var text = Core.Text.Strings.Get(key, L.Language);
        // 장비가 보낸 설명, 소켓 오류 이름
        var detail = _last.ErrorArgs.Count > 0 ? _last.ErrorArgs[^1] : "";
        return detail.Length > 0 ? $"{text} ({detail})" : text;
    }

    private static string Size(long bytes) => bytes switch
    {
        < 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes} B"),
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024d:0.#} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024d * 1024):0.#} MB"),
    };

    internal void Update(TftpTransferEvent e)
    {
        _last = e;
        Raise("");
    }

    internal void Apply(UiText l)
    {
        L = l;
        Raise("");
    }
}
