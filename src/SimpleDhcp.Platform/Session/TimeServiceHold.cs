namespace SimpleDhcp.Platform;

/// <summary>
/// UDP 123을 쓰는 시간 서비스를 어댑터들이 함께 멈춰 둔다(설계 14장). 처음 쓰는 어댑터에서 멈추고
/// 마지막 어댑터가 놓을 때 다시 시작한다. 멈추기 전에 복원 파일에 적어 비정상 종료 뒤에도 되돌린다.
/// 원래 멈춰 있던 서비스는 건드리지 않는다. 알림과 오류는 어댑터와 관계없다.
/// </summary>
internal sealed class TimeServiceHold(
    ITimeService service, IRestoreStore store, Action<SessionNotice> tell, Action<SessionError> fail)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    // 아래는 _gate
    private readonly HashSet<object> _holders = [];
    /// <summary>이 프로세스가 멈춰 둔 상태. 복원 파일을 읽지 못하게 되어도 다시 시작해야 한다.</summary>
    private bool _stopped;

    /// <summary>
    /// 서비스가 123번을 놓게 한다. 멈추지 못하면 예외이며, 그때는 서비스를 원래대로 둔다.
    /// cancel은 차례를 기다리는 것만 끊는다. 멈추기 시작하면 끝까지 한다.
    /// </summary>
    public async Task AcquireAsync(object holder, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (await service.IsActiveAsync(CancellationToken.None).ConfigureAwait(false))
            {
                store.SetTimeServiceStopped(true);
                _stopped = true;
                try
                {
                    await service.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // 멈춤 요청이 늦게 이루어질 수 있어 다시 시작해 둔다
                    await RestartAsync(announce: false).ConfigureAwait(false);
                    throw;
                }
                tell(new SessionNotice(NoticeCodes.TimeServiceStopped, []));
            }
            _holders.Add(holder);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>마지막이면 다시 시작한다. 다시 시작하지 못하면 false. 쥔 적이 없으면 아무것도 하지 않는다.</summary>
    public async Task<bool> ReleaseAsync(object holder)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_holders.Remove(holder) || _holders.Count > 0) return true;
            return await RestartAsync(announce: true).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>쥔 어댑터가 없는데 멈춘 기록이 있으면 다시 시작한다.</summary>
    public async Task<bool> RecoverAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return _holders.Count > 0 || await RestartAsync(announce: true).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> RestartAsync(bool announce)
    {
        if (!_stopped && !Recorded()) return true;
        try
        {
            await service.StartAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            fail(new SessionError(ErrorCodes.TimeServiceStartFailed, [ErrorText.Reason(e)])); // 기록은 남긴다
            return false;
        }
        _stopped = false;
        try
        {
            store.SetTimeServiceStopped(false);
        }
        catch (Exception e)
        {
            fail(new SessionError(ErrorCodes.RestoreFileDeleteFailed, [ErrorText.Reason(e)]));
            return false;
        }
        if (announce) tell(new SessionNotice(NoticeCodes.TimeServiceRestarted, []));
        return true;
    }

    private bool Recorded()
    {
        try
        {
            return store.TimeServiceStopped;
        }
        catch (Exception e)
        {
            // 손상된 파일은 읽는 쪽에서 따로 알린다
            System.Diagnostics.Trace.TraceWarning("Cannot read the restore file: {0}", e.Message);
            return false;
        }
    }
}
