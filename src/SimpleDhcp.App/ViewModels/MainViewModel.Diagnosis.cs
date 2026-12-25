using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Diagnostics;

namespace SimpleDhcp.App.ViewModels;

/// <summary>장비 목록 위의 진단 한 줄. 어댑터마다 따로 본다.</summary>
public sealed record AdviceItem(string AdapterId, AdviceKind Kind, string Text, bool IsInfo,
    bool ShowFind = false, string FindText = "", string FindHint = "");

/// <summary>연결 진단(설계 10장).</summary>
public sealed partial class MainViewModel
{
    private static readonly TimeSpan AdviceCheck = TimeSpan.FromSeconds(1);

    /// <summary>동작 중인 어댑터의 진단.</summary>
    private readonly Dictionary<string, ConnectionAdvisor> _advisors = [];
    private ITimer? _adviceTimer;
    private IReadOnlyList<AdviceItem> _advices = [];

    public IReadOnlyList<AdviceItem> Advices => _advices;
    /// <summary>작업 5의 [고정 IP 장비 찾기]는 NoRequest인 줄에 붙인다. 이 값은 첫 줄의 것이다.</summary>
    public AdviceKind? AdviceKind => _advices.Count > 0 ? _advices[0].Kind : null;
    public bool HasAdvice => _advices.Count > 0;
    public bool IsAdviceInfo => _advices.Count > 0 && _advices[0].IsInfo;
    public string AdviceText => string.Join("\n", _advices.Select(a => a.Text));

    private string Text(Advice advice) => advice.Kind switch
    {
        Core.Diagnostics.AdviceKind.NoLink => L.AdviceNoLink,
        Core.Diagnostics.AdviceKind.NoRequest => L.AdviceNoRequest,
        Core.Diagnostics.AdviceKind.OfferNotAccepted => L.AdviceOfferNotAccepted,
        Core.Diagnostics.AdviceKind.PoolExhausted => L.AdvicePoolExhausted,
        Core.Diagnostics.AdviceKind.LinkFlapping => L.AdviceLinkFlapping,
        Core.Diagnostics.AdviceKind.SlowLink => L.Format("advice_slowlink", advice.SpeedMbps),
        _ => throw new InvalidOperationException("Unknown advice"),
    };

    private void StartAdvice(string adapterId)
    {
        var advisor = new ConnectionAdvisor(_deps.Time);
        _advisors[adapterId] = advisor;
        advisor.Start();
        SetSpeed(adapterId, advisor);
        // 30초, 10초처럼 시간이 지나야 생기는 안내가 있다
        _adviceTimer ??= _deps.Time.CreateTimer(_ => _deps.Post(UpdateAdvice), null, AdviceCheck, AdviceCheck);
    }

    private void StopAdvice(string adapterId)
    {
        if (!_advisors.Remove(adapterId) || _advisors.Count > 0) return;
        DisposeAdvice();
    }

    private void DisposeAdvice()
    {
        _adviceTimer?.Dispose();
        _adviceTimer = null;
    }

    private void UpdateAdvice()
    {
        if (_disposed) return;
        var order = Adapters.Select(a => a.Id).ToList();
        var latest = new List<AdviceItem>();
        foreach (var (id, advisor) in _advisors.OrderBy(p => order.IndexOf(p.Key)))
        {
            if (advisor.Current is not { } advice) continue;
            var text = ShowNames ? NameOf(id) + ": " + Text(advice) : Text(advice);
            // 속도 안내는 오류가 아니라 참고 정보다
            latest.Add(new(id, advice.Kind, text, advice.Kind == Core.Diagnostics.AdviceKind.SlowLink,
                advice.Kind == Core.Diagnostics.AdviceKind.NoRequest && !IsFinding, L.StaticFind, L.StaticFindHint));
        }
        if (latest.SequenceEqual(_advices)) return;
        _advices = latest;
        Raise(nameof(Advices));
        Raise(nameof(AdviceKind));
        Raise(nameof(HasAdvice));
        Raise(nameof(IsAdviceInfo));
        Raise(nameof(AdviceText));
    }

    private void SetSpeed(string adapterId, ConnectionAdvisor advisor)
        // 무선의 협상 속도는 케이블과 상관이 없다
        => advisor.SetSpeed(Row(adapterId)?.Info is { IsWired: true, IsUp: true } adapter ? adapter.LinkSpeed : null);

    private void UpdateSpeed()
    {
        foreach (var (id, advisor) in _advisors) SetSpeed(id, advisor);
        UpdateAdvice();
    }

    private void LinkChanged(string? adapterId, bool up)
    {
        if (adapterId is not null && _advisors.TryGetValue(adapterId, out var advisor)) advisor.SetLink(up);
        UpdateAdvice();
        // 다시 붙은 뒤의 속도를 읽는다
        if (up) _ = RefreshAdaptersAsync();
    }

    private void OnActivity(string adapterId, DhcpActivity activity) => _deps.Post(() =>
    {
        if (_disposed || !_advisors.TryGetValue(adapterId, out var advisor)) return;
        advisor.Observe(activity);
        UpdateAdvice();
    });

    private void Diagnose(string adapterId, LeaseEvent e)
    {
        var advisor = _advisors.GetValueOrDefault(adapterId);
        switch (e.Kind)
        {
            case LeaseEventKind.PoolExhausted:
                advisor?.PoolExhausted();
                break;
            case LeaseEventKind.Granted or LeaseEventKind.Renewed when e.Lease is { } lease:
                advisor?.Granted(lease.Mac);
                // 옮겨 온 장비는 다른 어댑터에서는 없어진 것이다
                foreach (var other in _advisors.Values.Where(a => a != advisor)) other.Released(lease.Mac);
                break;
            case LeaseEventKind.Released or LeaseEventKind.Declined when e.Lease is { } lease:
                advisor?.Released(lease.Mac);
                break;
        }
        UpdateAdvice();
    }
}
