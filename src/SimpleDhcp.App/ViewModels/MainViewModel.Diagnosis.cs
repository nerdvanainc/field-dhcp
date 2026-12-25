using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Diagnostics;

namespace SimpleDhcp.App.ViewModels;

/// <summary>장비 목록 위의 연결 진단 한 줄(설계 10장).</summary>
public sealed partial class MainViewModel
{
    private static readonly TimeSpan AdviceCheck = TimeSpan.FromSeconds(1);

    private readonly ConnectionAdvisor _advisor;
    private ITimer? _adviceTimer;
    private Advice? _advice;

    /// <summary>작업 5의 [고정 IP 장비 찾기]는 NoRequest일 때 붙인다.</summary>
    public AdviceKind? AdviceKind => _advice?.Kind;
    public bool HasAdvice => _advice is not null;
    /// <summary>속도 안내는 오류가 아니라 참고 정보다.</summary>
    public bool IsAdviceInfo => _advice?.Kind == Core.Diagnostics.AdviceKind.SlowLink;

    public string AdviceText => _advice switch
    {
        null => "",
        { Kind: Core.Diagnostics.AdviceKind.NoLink } => L.AdviceNoLink,
        { Kind: Core.Diagnostics.AdviceKind.NoRequest } => L.AdviceNoRequest,
        { Kind: Core.Diagnostics.AdviceKind.OfferNotAccepted } => L.AdviceOfferNotAccepted,
        { Kind: Core.Diagnostics.AdviceKind.PoolExhausted } => L.AdvicePoolExhausted,
        { Kind: Core.Diagnostics.AdviceKind.LinkFlapping } => L.AdviceLinkFlapping,
        { Kind: Core.Diagnostics.AdviceKind.SlowLink } a => L.Format("advice_slowlink", a.SpeedMbps),
        _ => throw new InvalidOperationException("Unknown advice"),
    };

    private void StartAdvice()
    {
        _advisor.Start();
        UpdateSpeed();
        // 30초, 10초처럼 시간이 지나야 생기는 안내가 있다
        _adviceTimer?.Dispose();
        _adviceTimer = _deps.Time.CreateTimer(_ => _deps.Post(UpdateAdvice), null, AdviceCheck, AdviceCheck);
        UpdateAdvice();
    }

    private void StopAdvice()
    {
        _adviceTimer?.Dispose();
        _adviceTimer = null;
        _advisor.Stop();
        UpdateAdvice();
    }

    private void UpdateAdvice()
    {
        if (_disposed) return;
        var latest = _advisor.Current;
        if (latest == _advice) return;
        _advice = latest;
        Raise(nameof(AdviceKind));
        Raise(nameof(HasAdvice));
        Raise(nameof(IsAdviceInfo));
        Raise(nameof(AdviceText));
    }

    private void UpdateSpeed()
    {
        // 무선의 협상 속도는 케이블과 상관이 없다
        _advisor.SetSpeed(_selected?.Info is { IsWired: true, IsUp: true } adapter ? adapter.LinkSpeed : null);
        UpdateAdvice();
    }

    private void LinkChanged(bool up)
    {
        _advisor.SetLink(up);
        UpdateAdvice();
        // 다시 붙은 뒤의 속도를 읽는다
        if (up) _ = RefreshAdaptersAsync();
    }

    private void OnActivity(string adapterId, DhcpActivity activity) => _deps.Post(() =>
    {
        if (_disposed) return;
        _advisor.Observe(activity);
        UpdateAdvice();
    });

    private void Diagnose(LeaseEvent e)
    {
        switch (e.Kind)
        {
            case LeaseEventKind.PoolExhausted:
                _advisor.PoolExhausted();
                break;
            case LeaseEventKind.Granted or LeaseEventKind.Renewed when e.Lease is { } lease:
                _advisor.Granted(lease.Mac);
                break;
            case LeaseEventKind.Released or LeaseEventKind.Declined when e.Lease is { } lease:
                _advisor.Released(lease.Mac);
                break;
        }
        UpdateAdvice();
    }
}
