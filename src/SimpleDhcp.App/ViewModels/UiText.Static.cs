namespace SimpleDhcp.App.ViewModels;

/// <summary>고정 IP 장비 찾기의 XAML 문구.</summary>
public sealed partial class UiText
{
    public string StaticBadge => Get("static_badge");
    public string StaticFind => Get("static_find");
    public string StaticAlert => Get("static_alert");
    public string StaticFindHint => Get("static_find_hint");
    public string StaticConnect => Get("static_connect");
    public string StaticConnecting => Get("static_connecting");
    public string StaticConnectHint => Get("static_connect_hint");
    public string SetStatic => Get("set_static");
    public string SetStaticHint => Get("set_static_hint");
}
