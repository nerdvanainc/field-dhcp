namespace SimpleDhcp.Core.Text;

/// <summary>고정 IP 장비 찾기 화면의 문구.</summary>
public static partial class Strings
{
    private static (string Key, (string Ko, string En) Text)[] Static =>
    [
        ("ui.static_badge", ("고정 IP", "Static IP")),
        ("ui.static_find", ("고정 IP 장비 찾기", "Find static IP devices")),
        ("ui.static_find_hint", ("흔한 대역을 훑는 동안 PC에 임시 IP를 잠시 추가했다가 지웁니다. 대역당 약 7초 걸립니다.", "Adds a temporary IP to this PC while scanning common subnets, then removes it. About 7 s per subnet.")),
        ("ui.static_preparing", ("찾을 준비를 하는 중…", "Preparing the search…")),
        ("ui.static_finding", ("{0} 훑는 중 ({1}/{2})", "Scanning {0} ({1}/{2})")),
        ("ui.static_cancelling", ("취소하는 중…", "Cancelling…")),
        ("ui.static_cancelled", ("찾기를 취소했습니다.", "Search cancelled.")),
        ("ui.static_found_count", ("새로 찾은 장비 {0}개.", "New devices found: {0}.")),
        ("ui.static_none", ("새로 찾은 장비가 없습니다. 장비 전원을 껐다가 다시 켜 보세요.", "No new device found. Try turning the device off and on again.")),
        ("ui.static_none_known", ("새로 찾은 장비는 없습니다(이미 찾은 장비 {0}개). 찾는 장비가 없으면 전원을 껐다가 다시 켜 보세요.", "No new device (already found: {0}). If yours is missing, turn it off and on again.")),
        ("ui.static_unfinished", ("찾기를 끝내지 못했습니다. 랜선 연결을 확인하고 다시 찾으세요.", "The search did not finish. Check the cable and search again.")),
        ("ui.static_found", ("찾음 {0}", "Found {0}")),
        ("ui.static_other_ips", ("다른 IP: {0}", "Other IPs: {0}")),
        ("ui.static_connect", ("연결", "Connect")),
        ("ui.static_connecting", ("연결 중…", "Connecting…")),
        ("ui.static_connect_hint", ("이 장비의 대역에 맞는 임시 IP를 PC에 추가합니다. 장비 설정은 바꾸지 않습니다.", "Adds a temporary IP in this device's subnet to the PC. The device is not changed.")),
        ("ui.static_pc_address", ("PC에 추가한 주소 {0}", "Address added to this PC: {0}")),
        ("ui.static_prefix_invalid", ("접두사는 16에서 30 사이여야 합니다.", "The prefix must be between 16 and 30.")),
        ("ui.static_connect_failed", ("연결하지 못했습니다.", "Could not connect.")),
        ("ui.static_confirm_title", ("장비 찾기 전 확인", "Confirm before searching")),
        ("ui.static_confirm", ("이 어댑터는 DHCP로 주소를 받았거나 게이트웨이가 있어, 이미 쓰고 있는 망에 연결된 것으로 보입니다. 훑는 동안 PC에 임시 IP를 추가합니다.", "This adapter got its address by DHCP or has a gateway, so it seems to be on a network in use. The search adds temporary IPs to this PC.")),
        ("ui.static_confirm_risk", ("임시 IP가 다른 장비의 IP와 겹치면 그 장비의 통신이 끊길 수 있습니다. 장비와 직접 연결한 경우에만 계속하세요.", "A temporary IP that collides with another device can cut that device off. Continue only if the adapter is wired directly to your device.")),
        ("ui.static_alert", ("고정 IP 장비 발견", "Static IP device found")),
        ("ui.static_alert_many", ("고정 IP 장비 {0}개 발견", "{0} static IP devices found")),
        ("ui.set_static", ("고정 IP 장비를 찾을 대역", "Subnets to search for static IP devices")),
        ("ui.set_static_hint", ("a.b.c.0/24 형식으로 한 줄에 하나씩 또는 쉼표로 구분해 적습니다. 비우면 기본 목록입니다.", "Write a.b.c.0/24, one per line or comma separated. Empty = default list.")),
        ("ui.set_static_time", ("훑기는 대역당 약 7초입니다. 지금 목록은 {0}개, 약 {1}초입니다.", "About 7 s per subnet. This list: {0} subnet(s), about {1} s.")),
        ("ui.set_static_error", ("사설 주소의 /24 대역을 a.b.c.0/24 형식으로 32개까지 적으세요.", "Use up to 32 private /24 subnets written as a.b.c.0/24.")),
    ];
}
