namespace SimpleDhcp.App.ViewModels;

/// <summary>설정 창 맨 아래의 "프로그램 정보". 웹에는 링크를 누를 때만 접속한다.</summary>
public sealed partial class SettingsViewModel
{
    public string ProductText => AppInfo.ProductName + " " + AppInfo.Version;
    public string MadeByText => L.Format("about_made", AppInfo.Company);
    public string Website => AppInfo.Website;

    public async Task OpenWebsiteAsync()
    {
        if (await _main.OpenUriAsync(new Uri(AppInfo.Website))) return;
        var copied = await _main.CopyTextAsync(AppInfo.Website);
        StatusText = L.Format(copied ? "about_open_failed" : "open_failed", AppInfo.Website);
        Raise(nameof(StatusText));
    }
}
