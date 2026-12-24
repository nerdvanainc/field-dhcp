namespace SimpleDhcp.App;

/// <summary>프로그램과 제작자 정보. 주소와 회사 이름은 여기에만 둔다.</summary>
internal static class AppInfo
{
    public const string ProductName = "Simple DHCP";
    public const string Company = "Nerdvana Inc.";
    public const string Website = "https://nerdvana.co.kr";

    public static string Version => typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "";
}
