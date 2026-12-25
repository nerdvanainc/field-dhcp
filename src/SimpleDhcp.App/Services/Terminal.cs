using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using SimpleDhcp.Core.Services;

namespace SimpleDhcp.App.Services;

/// <summary>SSH와 TELNET을 여는 설정. Program이 비어 있으면 자동 선택이다.</summary>
public sealed record TerminalSettings(string User, string Program, string Arguments);

public enum TerminalError
{
    None, BadUser, UserRequired, BadArguments, ProgramNotFound, NoSsh, NoTelnet, NoTerminal, LaunchFailed,
}

/// <summary>터미널을 연다. 데모와 시험은 실제 프로그램을 띄우지 않는 것을 넣는다.</summary>
public interface ITerminal
{
    TerminalError Open(ServiceKind kind, IPAddress address, int port, TerminalSettings settings);
}

internal sealed record LaunchPlan(string Program, IReadOnlyList<string> Args);

/// <summary>
/// 실행 파일 찾기. 현재 폴더에 심어 둔 파일이 실행되지 않게 알려진 폴더와 PATH의 절대 경로만 본다.
/// </summary>
internal sealed class TerminalLocator(bool windows, Func<string, string?> env, Func<string, bool> exists)
{
    public static bool IsFullPath(bool windows, string path)
        => windows
            ? path.Length > 2 && ((char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/') || path.StartsWith(@"\\", StringComparison.Ordinal))
            : path.StartsWith('/');

    /// <summary>이름이나 전체 경로로 찾는다. 없으면 null.</summary>
    public string? Find(string name)
    {
        if (IsFullPath(windows, name)) return exists(name) ? name : null;
        if (name.Contains('/') || (windows && name.Contains('\\'))) return null;
        var file = windows && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name + ".exe" : name;
        var separator = windows ? '\\' : '/';
        var path = (env("PATH") ?? "").Split(windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries)
            .Select(d => d.Trim('"'));
        return KnownFolders().Concat(path).Where(d => IsFullPath(windows, d))
            .Select(d => d.TrimEnd(separator) + separator + file).FirstOrDefault(exists);
    }

    private IEnumerable<string> KnownFolders()
    {
        if (!windows) yield break;
        foreach (var (variable, folder) in new[]
        {
            ("LOCALAPPDATA", @"Microsoft\WindowsApps"), ("SystemRoot", @"System32\OpenSSH"), ("SystemRoot", "System32"),
            ("ProgramFiles", "PuTTY"), ("ProgramFiles(x86)", "PuTTY"),
        })
            if (env(variable) is { Length: > 0 } root) yield return root + "\\" + folder;
    }
}

/// <summary>
/// 인자 만들기. 바꿔 넣는 값은 우리가 준 IP, 확인한 포트 번호, 검사한 사용자 이름뿐이며 장비가 보낸 문자열은 넣지 않는다.
/// </summary>
internal static class TerminalCommands
{
    /// <summary>Linux 터미널과 그 뒤에 실행할 명령을 적는 방법.</summary>
    private static readonly (string Name, string[] Before)[] LinuxTerminals =
    [
        ("x-terminal-emulator", ["-e"]), ("gnome-terminal", ["--"]), ("konsole", ["-e"]), ("xfce4-terminal", ["-x"]),
        ("mate-terminal", ["-x"]), ("lxterminal", ["-e"]), ("kitty", []), ("alacritty", ["-e"]), ("xterm", ["-e"]),
    ];

    public static (LaunchPlan? Plan, TerminalError Error) Plan(ServiceKind kind, IPAddress address, int port,
        TerminalSettings settings, bool windows, Func<string, string?> find)
    {
        static (LaunchPlan?, TerminalError) Fail(TerminalError error) => (null, error);
        static (LaunchPlan?, TerminalError) Run(string program, IEnumerable<string> args)
            => (new LaunchPlan(program, args.ToArray()), TerminalError.None);

        if (kind is not (ServiceKind.Ssh or ServiceKind.Telnet)) throw new ArgumentException("Not a terminal service", nameof(kind));
        if (!SshUser.IsValid(settings.User)) return Fail(TerminalError.BadUser);
        var ip = address.ToString();
        var number = port.ToString(CultureInfo.InvariantCulture);

        if (settings.Program.Length > 0)
        {
            if (Split(settings.Arguments) is not { } tokens) return Fail(TerminalError.BadArguments);
            if (settings.User.Length == 0 && tokens.Any(t => t.Contains("{user}", StringComparison.Ordinal)))
                return Fail(TerminalError.UserRequired);
            if (find(settings.Program) is not { } custom) return Fail(TerminalError.ProgramNotFound);
            // 나눈 뒤에 바꿔 넣어야 값이 인자 경계를 바꾸지 못한다
            return Run(custom, tokens.Select(t => t.Replace("{protocol}", kind == ServiceKind.Ssh ? "ssh" : "telnet")
                .Replace("{ip}", ip).Replace("{port}", number).Replace("{user}", settings.User)));
        }

        List<string> command;
        if (kind == ServiceKind.Ssh)
        {
            if (find("ssh") is not { } ssh) return Fail(TerminalError.NoSsh);
            command = [ssh];
            if (port != 22) command.AddRange(["-p", number]);
            command.Add(settings.User.Length > 0 ? settings.User + "@" + ip : ip);
            // Windows Terminal이 없으면 콘솔 프로그램이 새 콘솔 창을 얻는다
            if (windows) return find("wt") is { } wt ? Run(wt, command.Prepend("new-tab")) : Run(ssh, command.Skip(1));
        }
        else
        {
            if (windows && find("putty") is { } putty) return Run(putty, ["-telnet", "-P", number, ip]);
            if (find("telnet") is not { } telnet) return Fail(TerminalError.NoTelnet);
            command = [telnet, ip, number];
            if (windows) return Run(telnet, command.Skip(1));
        }

        foreach (var (name, before) in LinuxTerminals)
            if (find(name) is { } terminal) return Run(terminal, before.Concat(command));
        return Fail(TerminalError.NoTerminal);
    }

    /// <summary>공백으로 나눈다. 큰따옴표 안의 공백은 남기고 "" 는 따옴표 하나다. 짝이 맞지 않으면 null.</summary>
    public static IReadOnlyList<string>? Split(string text)
    {
        var result = new List<string>();
        var token = new StringBuilder();
        bool quoted = false, any = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"')
            {
                if (quoted && i + 1 < text.Length && text[i + 1] == '"')
                {
                    token.Append('"');
                    i++;
                }
                else quoted = !quoted;
                any = true;
            }
            else if (!quoted && char.IsWhiteSpace(c))
            {
                if (any) result.Add(token.ToString());
                token.Clear();
                any = false;
            }
            else
            {
                token.Append(c);
                any = true;
            }
        }
        if (quoted) return null;
        if (any) result.Add(token.ToString());
        return result;
    }
}

/// <summary>실행. 화면 프로세스의 일반 권한으로 셸을 거치지 않고 띄운다.</summary>
internal sealed class SystemTerminal(bool windows, Func<string, string?> find, Action<LaunchPlan> start) : ITerminal
{
    public static SystemTerminal Create()
    {
        var windows = OperatingSystem.IsWindows();
        var locator = new TerminalLocator(windows, Environment.GetEnvironmentVariable, File.Exists);
        return new(windows, locator.Find, plan => Process.Start(StartInfo(plan))?.Dispose());
    }

    public static ProcessStartInfo StartInfo(LaunchPlan plan)
    {
        var info = new ProcessStartInfo(plan.Program)
        {
            UseShellExecute = false,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        foreach (var arg in plan.Args) info.ArgumentList.Add(arg);
        return info;
    }

    public TerminalError Open(ServiceKind kind, IPAddress address, int port, TerminalSettings settings)
    {
        var (plan, error) = TerminalCommands.Plan(kind, address, port, settings, windows, find);
        if (plan is null) return error;
        try
        {
            start(plan);
            return TerminalError.None;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        {
            Trace.TraceWarning("Cannot start the terminal: {0}", e.Message);
            return TerminalError.LaunchFailed;
        }
    }
}
