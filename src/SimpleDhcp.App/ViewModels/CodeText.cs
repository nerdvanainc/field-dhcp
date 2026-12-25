using System.Globalization;
using SimpleDhcp.Core.Text;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.ViewModels;

/// <summary>서버가 내는 코드와 인자를 화면 문구로 바꾼다. 모르는 코드는 그대로 보여 준다.</summary>
public static class CodeText
{
    public static (string Text, string? Detail) Error(string code, IReadOnlyList<string> args, string language)
        => Render("error.", code, args, language);

    public static (string Text, string? Detail) Notice(string code, IReadOnlyList<string> args, string language)
        => Render("notice.", code, args, language);

    private static (string, string?) Render(string prefix, string code, IReadOnlyList<string> args, string language)
    {
        var key = prefix + code;
        if (!Strings.Keys.Contains(key)) return (string.Join(' ', args.Prepend(code)), null);

        string Arg(int i) => i < args.Count ? args[i] : "";
        string T(string k) => Strings.Get(k, language);
        var first = Arg(0);
        var second = Arg(1);
        string? detail = null;
        var suffix = "";
        switch (prefix + code)
        {
            case "error." + ErrorCodes.ConfigInvalid:
                if (Strings.Keys.Contains("config." + first)) first = T("config." + first);
                break;
            case "error." + ErrorCodes.ConnectedNetwork:
                if (first == "true") suffix += " " + T("app.dhcp-address");
                if (second == "true") suffix += " " + T("app.has-gateway");
                break;
            case "error." + ErrorCodes.OtherServer:
            case "error." + ErrorCodes.OtherServerSeen:
                if (first.Length == 0) first = T("app.unknown-server");
                break;
            case "error." + ErrorCodes.PortInUse:
                if (second.Length == 0) second = T("app.unknown-owner");
                break;
            case "error." + ErrorCodes.TftpFolderInvalid:
                if (Strings.Keys.Contains("tftp-folder." + first)) first = T("tftp-folder." + first);
                break;
            case "error." + ErrorCodes.RestoreFileInvalid:
            case "error." + ErrorCodes.Unverified:
            case "error." + ErrorCodes.RestoreFailed:
            case "error." + ErrorCodes.RestoreFileDeleteFailed:
            case "error." + ErrorCodes.SaveFailed:
            case "error." + ErrorCodes.AddressFailed:
            case "error." + ErrorCodes.FirewallFailed:
            case "error." + ErrorCodes.FirewallCloseFailed:
            case "error." + ErrorCodes.TransportFailed:
            case "error." + ErrorCodes.StartFailed:
            case "error." + ErrorCodes.TimeServiceStopFailed:
            case "error." + ErrorCodes.TimeServiceStartFailed:
            case "error." + ErrorCodes.TimeFirewallFailed:
            case "error." + ErrorCodes.TimeServerFailed:
            case "error." + ErrorCodes.TftpFirewallFailed:
            case "error." + ErrorCodes.TftpServerFailed:
            case "error." + ErrorCodes.HelperLaunchFailed:
            case "error." + ErrorCodes.HelperExited:
            case "error." + ErrorCodes.ListenFailed:
            case "error." + ErrorCodes.FindFailed:
            case "error." + ErrorCodes.ConnectFailed:
            case "notice." + NoticeCodes.Unverified:
            case "notice." + NoticeCodes.FirewallManual:
            case "notice." + NoticeCodes.AddressReapplyFailed:
            case "notice." + NoticeCodes.TransportRecreateFailed:
            case "notice." + NoticeCodes.SendFailed:
            case "notice." + NoticeCodes.PacketFailed:
                detail = first.Length > 0 ? first : null;
                break;
            case "error." + ErrorCodes.TemporaryRemoveFailed:
            case "notice." + NoticeCodes.FindSkippedFailed:
                detail = second.Length > 0 ? second : null;
                break;
        }
        return (string.Format(CultureInfo.InvariantCulture, T(key), first, second).TrimEnd() + suffix, detail);
    }
}
