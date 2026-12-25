using SimpleDhcp.Core.Storage;
using SimpleDhcp.Core.Text;

namespace SimpleDhcp.App.ViewModels;

/// <summary>설정 창이 저장한 것을 반영한다.</summary>
public sealed partial class MainViewModel
{
    /// <summary>서버를 다시 시작해야 반영되는 설정.</summary>
    internal sealed record StartSettings(string Pools, int LeaseMinutes, bool SendGateway, string Dns, bool TimeServer, string Tftp);

    private StartSettings? _startedWith;
    /// <summary>마지막으로 시작할 때 고른 어댑터.</summary>
    private List<string> _startedIds = [];

    private StartSettings Snapshot()
    {
        var s = _data.Settings;
        var pools = _startedIds.Select(id => SavedSettings(id)).Select(a => $"{a.Id}={a.PoolFirst}-{a.PoolLast}");
        // 꺼져 있으면 폴더나 부팅 파일 이름을 바꿔도 달라지는 것이 없다
        var tftp = s.Tftp ? string.Join('\n', s.TftpFolder, s.TftpAllowWrite, s.BootFile) : "";
        return new(string.Join(";", pools), s.LeaseMinutes, s.SendGateway, string.Join(",", s.Dns), s.TimeServer, tftp);
    }

    internal bool NeedsRestart => IsActive && _startedWith is not null && _startedWith != Snapshot();

    internal async Task SettingsSavedAsync()
    {
        ReadScanSettings();
        ApplyLanguage();
        RefreshReservations();
        // 접속 명령에 사용자 이름이 들어간다
        RaiseState();
        Changed();
        await PushReservationsAsync();
    }

    private void ApplyLanguage()
    {
        var language = Strings.ResolveLanguage(_data.Settings.Language, _ui);
        if (language == Language) return;
        L = new UiText(language);
        foreach (var message in Messages.Concat(Adapters.SelectMany(a => a.Errors)).Distinct()) message.Apply(L);
        foreach (var card in Devices) card.ApplyLanguage(L);
        foreach (var transfer in Transfers) transfer.Apply(L);
        RaiseState();
    }
}
