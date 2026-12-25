using SimpleDhcp.Core.Storage;
using SimpleDhcp.Core.Text;

namespace SimpleDhcp.App.ViewModels;

/// <summary>설정 창이 저장한 것을 반영한다.</summary>
public sealed partial class MainViewModel
{
    /// <summary>서버를 다시 시작해야 반영되는 설정.</summary>
    internal sealed record StartSettings(string PoolFirst, string PoolLast, int LeaseMinutes, bool SendGateway, string Dns);

    private StartSettings? _startedWith;

    private StartSettings Snapshot()
    {
        var s = _data.Settings;
        return new(s.PoolFirst, s.PoolLast, s.LeaseMinutes, s.SendGateway, string.Join(",", s.Dns));
    }

    internal bool NeedsRestart => IsActive && _startedWith is not null && _startedWith != Snapshot();

    internal async Task SettingsSavedAsync()
    {
        ReadScanSettings();
        ApplyLanguage();
        RefreshReservations();
        // 접속 명령에 사용자 이름이 들어간다
        foreach (var card in Devices) card.Refresh();
        Changed();
        await PushReservationsAsync();
    }

    private void ApplyLanguage()
    {
        var language = Strings.ResolveLanguage(_data.Settings.Language, _ui);
        if (language == Language) return;
        L = new UiText(language);
        foreach (var message in Messages) message.Apply(L);
        foreach (var card in Devices) card.ApplyLanguage(L);
        foreach (var item in Adapters) item.Update(item.Info, Describe(item.Info));
        RaiseState();
    }
}
