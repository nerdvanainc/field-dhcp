using System.Net;
using System.Globalization;

namespace SimpleDhcp.App.ViewModels;

/// <summary>
/// 듣기나 훑기로 찾은 고정 IP 장비의 카드 상태(설계 9장). 서비스 확인, 별명, PING 등을 DHCP 카드와 같이 쓰도록
/// 같은 카드에 표시만 둔다. 같은 MAC이 DHCP로 IP를 받으면 표시를 지운다. 값은 MainViewModel이 정한다.
/// </summary>
public sealed partial class DeviceCardViewModel
{
    public bool IsStatic { get; internal set; }
    /// <summary>이 어댑터에서 본 주소. 가장 최근 것이 앞이다.</summary>
    internal readonly List<IPAddress> StaticAddresses = [];
    /// <summary>이번 실행에서 처음 찾은 때.</summary>
    internal DateTimeOffset FirstFoundAt;

    private IEnumerable<IPAddress> OtherAddresses => StaticAddresses.Where(a => !a.Equals(Address));
    public bool HasOtherAddresses => IsStatic && OtherAddresses.Any();
    public string OtherAddressesText => HasOtherAddresses ? L.Format("static_other_ips", string.Join(", ", OtherAddresses)) : "";

    /// <summary>PC와 대역이 달라 [연결]이 필요하다.</summary>
    public bool ShowConnect { get; internal set; }
    public bool IsConnecting { get; internal set; }
    public bool CanConnect => ShowConnect && !IsConnecting;
    private string _prefix = "24";
    public string ConnectPrefix { get => _prefix; set => _prefix = value ?? ""; }
    /// <summary>PC에 추가한 주소/접두사. 없으면 빈 문자열.</summary>
    internal string PcAddress = "";
    public bool HasPcAddress => PcAddress.Length > 0;
    public string PcAddressText => HasPcAddress ? L.Format("static_pc_address", PcAddress) : "";
    /// <summary>[연결]이 실패한 이유. 언어를 바꿀 수 있게 코드로 둔다. ui.로 시작하면 화면 문구의 이름이다.</summary>
    internal (string Code, IReadOnlyList<string> Args)? ConnectFailure;
    public string ConnectError
    {
        get
        {
            if (ConnectFailure is not var (code, args)) return "";
            if (code.StartsWith("ui.", StringComparison.Ordinal)) return L.Get(code[3..]);
            var (text, detail) = CodeText.Error(code, args, L.Language);
            return detail is null ? text : text + "\n" + detail;
        }
    }
    public bool HasConnectError => ConnectError.Length > 0;

    private string FoundText => L.Format("static_found", GrantedAt.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture));

    internal void ClearConnect()
    {
        PcAddress = "";
        ConnectFailure = null;
        ShowConnect = false;
    }
}
