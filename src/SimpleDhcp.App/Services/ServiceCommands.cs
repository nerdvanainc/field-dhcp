using System.Net;
using SimpleDhcp.Core.Services;

namespace SimpleDhcp.App.Services;

/// <summary>
/// 접속 주소와 명령은 우리가 준 IP, 확인한 포트 번호, 검사한 사용자 이름으로만 만든다. 장비가 보낸 문자열은 넣지 않는다.
/// </summary>
internal static class ServiceCommands
{
    public static Uri? Url(IPAddress address, ServiceInfo service) => service.Kind switch
    {
        ServiceKind.Http => new Uri($"http://{address}:{service.Port}/"),
        ServiceKind.Https => new Uri($"https://{address}:{service.Port}/"),
        _ => null,
    };

    public static string? Command(IPAddress address, ServiceInfo service, string user = "") => service.Kind switch
    {
        ServiceKind.Ssh => (service.Port == 22 ? "ssh " : $"ssh -p {service.Port} ")
            + (user.Length > 0 && SshUser.IsValid(user) ? $"{user}@{address}" : address.ToString()),
        ServiceKind.Telnet => service.Port == 23 ? $"telnet {address}" : $"telnet {address} {service.Port}",
        _ => null,
    };
}
