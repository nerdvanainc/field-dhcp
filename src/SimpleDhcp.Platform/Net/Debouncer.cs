namespace SimpleDhcp.Platform;

/// <summary>처음 신호로부터 정해진 시간 뒤에 한 번만 알린다. 어댑터 하나를 꽂아도 알림이 여러 번 오기 때문이다.</summary>
internal sealed class Debouncer : IDisposable
{
    private readonly Lock _gate = new();
    private readonly TimeSpan _delay;
    private readonly Action _action;
    private readonly ITimer _timer;
    private bool _pending, _disposed;

    public Debouncer(TimeSpan delay, Action action, TimeProvider time)
    {
        _delay = delay;
        _action = action;
        _timer = time.CreateTimer(_ => Fire(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public void Signal()
    {
        lock (_gate)
        {
            if (_disposed || _pending) return;
            _pending = true;
            _timer.Change(_delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void Fire()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _pending = false;
        }
        try
        {
            _action();
        }
        catch (Exception e)
        {
            // 타이머 스레드의 예외는 프로세스를 죽인다
            System.Diagnostics.Trace.TraceError("Network change handler failed: {0}", e);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer.Dispose();
        }
    }
}
