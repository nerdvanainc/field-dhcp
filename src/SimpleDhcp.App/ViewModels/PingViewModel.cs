using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Pinging;
using SimpleDhcp.Core.Text;

namespace SimpleDhcp.App.ViewModels;

/// <summary>PING 창 하나의 상태. 보내기는 겹치지 않으며 결과는 화면 스레드에서 반영한다.</summary>
public sealed class PingViewModel : ObservableObject, IDisposable
{
    private const int TimeoutMs = 1000, LogLimit = 100;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    // 언어를 바꿔도 지난 줄을 다시 쓸 수 있게 문구가 아니라 내용을 남긴다
    private sealed record Entry(DateTimeOffset Time, IPAddress? From, IPAddress? To, double? Ms, string? Error);

    private readonly IPinger _pinger;
    private readonly Func<IPAddress?> _address;
    private readonly Func<string> _name;
    private readonly Func<string> _language;
    private readonly TimeProvider _time;
    private readonly Action<Action> _post;
    private readonly PingStats _stats = new();
    private readonly List<Entry> _entries = new();
    private ITimer? _timer;
    private CancellationTokenSource? _cancel;
    private IPAddress? _last;
    private bool _noAddressLogged, _inFlight, _disposed;
    private int _generation;

    public PingViewModel(IPinger pinger, Func<IPAddress?> address, Func<string> name,
        Func<string> language, TimeProvider time, Action<Action> post)
    {
        _pinger = pinger;
        _address = address;
        _name = name;
        _language = language;
        _time = time;
        _post = post;
        _last = address();
        Language = language();
    }

    public bool IsRunning => _timer is not null;
    /// <summary>지금 화면에 쓴 언어.</summary>
    public string Language { get; private set; } = "";
    public ObservableCollection<string> Log { get; } = new();
    public IReadOnlyList<PingSample> Bars { get; private set; } = [];

    private string T(string key) => Strings.Get("ui." + key.Replace('.', '_'), _language());

    public string TitleText => string.Format(CultureInfo.InvariantCulture, T("ping.title"), _name()) + " · " + AddressText;
    public string HeadingText => _name();
    public string AddressText => _last?.ToString() ?? T("ping.no_ip");
    public string ToggleText => T(IsRunning ? "ping.stop" : "ping.start");
    public string ResetText => T("ping.reset");
    public string SentLabel => T("ping.sent");
    public string ReceivedLabel => T("ping.received");
    public string LossLabel => T("ping.loss");
    public string MinLabel => T("ping.min");
    public string AvgLabel => T("ping.avg");
    public string MaxLabel => T("ping.max");
    public string RecentLabel => T("ping.recent");
    public string Note => T("ping.note");

    public string SentText => _stats.Sent.ToString(CultureInfo.InvariantCulture);
    public string ReceivedText => _stats.Received.ToString(CultureInfo.InvariantCulture);
    public string LossText => _stats.LossPercent.ToString("0.#", CultureInfo.InvariantCulture) + "%";
    public string MinText => Milliseconds(_stats.Min);
    public string AvgText => Milliseconds(_stats.Avg);
    public string MaxText => Milliseconds(_stats.Max);

    private static string Milliseconds(double? ms)
        => ms is { } v ? v.ToString("0.#", CultureInfo.InvariantCulture) + " ms" : "-";

    public void Start()
    {
        if (_disposed || IsRunning) return;
        _cancel = new CancellationTokenSource();
        _timer = _time.CreateTimer(_ => _post(SendOnce), null, Interval, Interval);
        Raise(nameof(IsRunning));
        Raise(nameof(ToggleText));
        SendOnce();
    }

    public void Stop()
    {
        if (!IsRunning) return;
        _generation++;
        _timer!.Dispose();
        _timer = null;
        var cancel = _cancel!;
        _cancel = null;
        cancel.Cancel();
        cancel.Dispose();
        Raise(nameof(IsRunning));
        Raise(nameof(ToggleText));
    }

    public void Toggle()
    {
        if (IsRunning) Stop();
        else Start();
    }

    public void Reset()
    {
        _generation++; // 지금 나가 있는 것의 결과는 세지 않는다
        _stats.Reset();
        _entries.Clear();
        Log.Clear();
        RaiseStats();
    }

    /// <summary>창 제목과 문구를 다시 읽게 한다.</summary>
    public void ApplyLanguage()
    {
        Language = _language();
        Log.Clear();
        foreach (var entry in _entries) Log.Insert(0, Format(entry));
        Raise("");
    }

    private void SendOnce()
    {
        if (!IsRunning) return;
        var address = _address();
        if (!Equals(address, _last))
        {
            if (address is not null && _last is not null) Append(new Entry(_time.GetLocalNow(), _last, address, null, null));
            _last = address;
            Raise(nameof(AddressText));
            Raise(nameof(TitleText));
        }
        if (address is null)
        {
            if (!_noAddressLogged) Append(new Entry(_time.GetLocalNow(), null, null, null, null));
            _noAddressLogged = true;
            return;
        }
        _noAddressLogged = false;
        if (_inFlight) return;

        _inFlight = true;
        var generation = _generation;
        Task<PingReply> send;
        try { send = _pinger.SendAsync(address, TimeoutMs, _cancel!.Token); }
        catch (Exception e) { send = Task.FromException<PingReply>(e); }
        send.ContinueWith(done => _post(() => Complete(generation, done)), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void Complete(int generation, Task<PingReply> done)
    {
        _inFlight = false;
        var failure = done.Exception; // 관찰해 둔다
        if (generation != _generation || !IsRunning || done.IsCanceled) return;
        var reply = failure is null ? done.Result : new PingReply(null, "error");
        Record(new PingSample(_time.GetLocalNow(), reply.RoundtripMs, reply.Error));
    }

    internal void Record(PingSample sample)
    {
        _stats.Add(sample);
        Append(new Entry(sample.Time, null, _last, sample.Ms, sample.Ms is null ? sample.Error ?? "failed" : null));
        RaiseStats();
    }

    private void Append(Entry entry)
    {
        _entries.Add(entry);
        Log.Insert(0, Format(entry)); // 새 줄이 위
        if (_entries.Count <= LogLimit) return;
        _entries.RemoveAt(0);
        Log.RemoveAt(Log.Count - 1);
    }

    private string Format(Entry e)
    {
        var time = e.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        if (e.Ms is { } ms) return $"{time}  {e.To}  {Milliseconds(ms)}";
        if (e.Error is { } code)
        {
            var key = code is "timeout" or "unreachable" or "ttl" or "failed" or "error" ? code : "failed";
            return $"{time}  {e.To}  {T("ping.error." + key)}";
        }
        return e.From is null
            ? $"{time}  {T("ping.no_ip")}"
            : $"{time}  {string.Format(CultureInfo.InvariantCulture, T("ping.ip_changed"), e.From, e.To)}";
    }

    private void RaiseStats()
    {
        Bars = _stats.Recent.ToArray();
        Raise(nameof(Bars));
        Raise(nameof(SentText));
        Raise(nameof(ReceivedText));
        Raise(nameof(LossText));
        Raise(nameof(MinText));
        Raise(nameof(AvgText));
        Raise(nameof(MaxText));
    }

    public void Dispose()
    {
        Stop();
        _disposed = true;
    }
}
