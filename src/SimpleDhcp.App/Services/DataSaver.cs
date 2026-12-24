using SimpleDhcp.Core.Storage;

namespace SimpleDhcp.App.Services;

/// <summary>
/// 저장을 화면 스레드 밖에서 차례로 한 번씩 한다. 내용의 사본은 화면 스레드에서 뜨므로
/// 저장 중에 별명이나 설정이 바뀌어도 충돌하지 않는다.
/// </summary>
public sealed class DataSaver
{
    private readonly Func<AppData> snapshot;
    private readonly Func<AppData, bool> save;
    private readonly Action<bool> saved;
    private readonly Action<Action> post;
    private readonly ITimer timer;
    private readonly TimeSpan delay;
    private readonly object gate = new();
    private Task tail = Task.CompletedTask;
    private bool scheduled, closed;

    /// <param name="post">화면 스레드로 넘기는 방법.</param>
    public DataSaver(Func<AppData> snapshot, Func<AppData, bool> save, Action<bool> saved, TimeProvider time,
        Action<Action> post, TimeSpan? delay = null)
    {
        this.snapshot = snapshot;
        this.save = save;
        this.saved = saved;
        this.post = post;
        this.delay = delay ?? TimeSpan.FromSeconds(1);
        timer = time.CreateTimer(_ => this.post(OnTimer), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public Task Pending
    {
        get { lock (gate) return tail; }
    }

    /// <summary>
    /// 곧 저장하도록 표시한다. 아무 스레드에서나 부른다.
    /// 첫 표시부터 시간을 재므로 변화가 계속 이어져도 저장이 밀리지 않는다.
    /// </summary>
    public void MarkDirty()
    {
        lock (gate)
        {
            if (scheduled || closed) return;
            scheduled = true;
            timer.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnTimer()
    {
        lock (gate)
        {
            if (!scheduled || closed) return;
        }
        SaveNow();
    }

    /// <summary>지금 사본을 떠서 저장 줄에 넣는다. 화면 스레드에서 부른다.</summary>
    public void SaveNow()
    {
        var data = snapshot();
        lock (gate)
        {
            if (closed) return;
            scheduled = false;
            tail = tail.ContinueWith(_ =>
            {
                var ok = TrySave(data);
                post(() => saved(ok));
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    /// <summary>종료할 때 마지막 상태를 같은 스레드에서 저장한다. 이후의 요청은 무시한다.</summary>
    public bool Flush()
    {
        Task pending;
        lock (gate)
        {
            if (closed) return true;
            closed = true;
            pending = tail;
        }
        timer.Dispose();
        pending.Wait(TimeSpan.FromSeconds(5));
        return pending.IsCompleted && TrySave(snapshot());
    }

    private bool TrySave(AppData data)
    {
        try { return save(data); }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceError("Save failed: {0}", e.Message);
            return false;
        }
    }
}
