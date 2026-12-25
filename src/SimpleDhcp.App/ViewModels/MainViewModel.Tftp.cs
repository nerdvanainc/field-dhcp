using System.Collections.ObjectModel;
using System.Net;
using SimpleDhcp.App.Services;
using SimpleDhcp.Core.Tftp;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.ViewModels;

/// <summary>TFTP 서버(설계 13장): 어댑터를 켤 때의 준비와 최근 전송 목록.</summary>
public sealed partial class MainViewModel
{
    private const int MaxTransfers = 20, MaxPendingTransfers = 100;
    /// <summary>목록은 1초에 네 번까지만 고친다.</summary>
    private static readonly TimeSpan TransferRefresh = TimeSpan.FromMilliseconds(250);

    private readonly Lock _transferGate = new();
    // 아래 둘은 _transferGate
    private readonly OrderedDictionary<(string, int, long), TftpUpdate> _pendingTransfers = [];
    private bool _transferScheduled;
    private ITimer? _transferTimer;
    private bool _transfersExpanded = true;

    public TftpService Tftp { get; private set; } = null!;
    /// <summary>새것이 위다.</summary>
    public ObservableCollection<TransferItem> Transfers { get; } = [];
    public bool HasTransfers => Transfers.Count > 0;
    public bool ShowTransfers => Tftp.IsServing || HasTransfers;
    public bool TransfersExpanded
    {
        get => _transfersExpanded;
        set
        {
            if (Set(ref _transfersExpanded, value)) Raise(nameof(TransfersToggle));
        }
    }
    public string TransfersToggle => TransfersExpanded ? "▾" : "▸";
    public string TransfersTitle => HasTransfers ? L.Format("tftp_recent_count", Transfers.Count) : L.TftpRecent;

    /// <summary>다른 알림보다 먼저 구독해야 화면을 고칠 때 켜짐 여부가 이미 맞다.</summary>
    private void InitializeTftp()
    {
        Tftp = new TftpService(_deps.Control, _deps.Time);
        _transferTimer = _deps.Time.CreateTimer(_ => _deps.Post(FlushTransfers), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Tftp.Transfer += OnTransfer;
    }

    /// <summary>켜라고 했고 폴더를 쓸 수 있는지. 아니면 이유 코드.</summary>
    private string? TftpFolderProblem() => TftpRootRules.Check(_data.Settings.TftpFolder);

    /// <summary>작업 스레드에서 온다. 모았다가 한 번에 화면에 옮긴다.</summary>
    internal void OnTransfer(TftpUpdate update)
    {
        lock (_transferGate)
        {
            _pendingTransfers[(update.AdapterId, update.Session, update.Transfer.Id)] = update;
            while (_pendingTransfers.Count > MaxPendingTransfers) _pendingTransfers.RemoveAt(0);
            if (_transferScheduled) return;
            _transferScheduled = true;
        }
        _transferTimer!.Change(TransferRefresh, Timeout.InfiniteTimeSpan);
    }

    private void FlushTransfers()
    {
        List<TftpUpdate> updates;
        lock (_transferGate)
        {
            updates = [.. _pendingTransfers.Values];
            _pendingTransfers.Clear();
            _transferScheduled = false;
        }
        if (_disposed || updates.Count == 0) return;
        foreach (var update in updates)
        {
            var key = (update.AdapterId, update.Session, update.Transfer.Id);
            var item = Transfers.FirstOrDefault(t => t.Key == key);
            if (item is null)
            {
                item = new TransferItem(key, update.Transfer, L)
                {
                    Device = DeviceName(update.AdapterId, update.Transfer.Remote.Address),
                };
                Transfers.Insert(0, item);
            }
            else item.Update(update.Transfer);
        }
        // 끝난 것부터 오래된 순서로 버린다
        while (Transfers.Count > MaxTransfers)
            Transfers.Remove(Transfers.LastOrDefault(t => t.Finished) ?? Transfers[^1]);
        Raise(nameof(HasTransfers));
        Raise(nameof(ShowTransfers));
        Raise(nameof(TransfersTitle));
    }

    private string DeviceName(string adapterId, IPAddress address)
    {
        var card = Devices.Where(c => address.Equals(c.Address) && (c.AdapterId ?? adapterId) == adapterId)
            .MaxBy(c => c.GrantedAt);
        var name = card is null ? "" : card.Alias.Length > 0 ? card.Alias : card.HostName;
        return name.Length > 0 ? $"{name} ({address})" : address.ToString();
    }

    /// <summary>전송을 끊고 임시 파일을 지운다. 앱 종료와 로그오프 때 부른다. 화면 스레드를 쓰지 않는다.</summary>
    public Task StopTransfersAsync() => Tftp.StopAllAsync();

    private void DisposeTftp()
    {
        Tftp.Transfer -= OnTransfer;
        Tftp.Dispose();
        _transferTimer?.Dispose();
    }
}
