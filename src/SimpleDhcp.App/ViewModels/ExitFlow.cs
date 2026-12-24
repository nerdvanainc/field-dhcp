using System.Diagnostics;

namespace SimpleDhcp.App.ViewModels;

public enum CloseChoice { StopAndExit, ToTray, Cancel }

/// <summary>창 닫기와 종료. 종료는 서버가 PC 설정을 되돌릴 때까지 최대 15초 기다린다.</summary>
public sealed class ExitFlow(
    Func<bool> isActive, Func<Task<CloseChoice>> ask, Func<Task> shutdown, TimeProvider time, Action hide, Action finish)
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private bool _asking;

    public bool IsExiting { get; private set; }
    public event Action? ExitStarted;

    public async Task CloseRequestedAsync()
    {
        if (IsExiting || _asking) return;
        if (!isActive())
        {
            await ExitAsync();
            return;
        }
        CloseChoice choice;
        _asking = true;
        try { choice = await ask(); }
        finally { _asking = false; }
        if (choice == CloseChoice.ToTray) hide();
        else if (choice == CloseChoice.StopAndExit) await ExitAsync();
    }

    public async Task ExitAsync()
    {
        if (IsExiting) return;
        IsExiting = true;
        ExitStarted?.Invoke();
        try
        {
            await shutdown().WaitAsync(Limit, time);
        }
        catch (Exception e)
        {
            // 남은 것은 연결이 끊긴 권한 프로세스와 다음 실행이 되돌린다
            Trace.TraceWarning("Shutdown did not finish: {0}", e.Message);
        }
        finish();
    }
}
