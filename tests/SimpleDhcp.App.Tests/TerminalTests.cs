using System.Net;
using SimpleDhcp.App.Services;
using SimpleDhcp.Core.Services;

namespace SimpleDhcp.App.Tests;

public class TerminalTests
{
    private static readonly IPAddress Ip = IPAddress.Parse("192.0.2.100");

    private static Func<string, string?> Installed(params string[] names)
        => name => names.Contains(name) ? "/bin/" + name : null;

    private static (LaunchPlan? Plan, TerminalError Error) Plan(ServiceKind kind, int port, bool windows, string[] installed,
        string user = "", string program = "", string args = "")
        => TerminalCommands.Plan(kind, Ip, port, new TerminalSettings(user, program, args), windows, Installed(installed));

    private static void Expect((LaunchPlan? Plan, TerminalError Error) result, string program, params string[] args)
    {
        Assert.Equal(TerminalError.None, result.Error);
        Assert.Equal(program, result.Plan!.Program);
        Assert.Equal(args, result.Plan.Args);
    }

    [Fact]
    public void Windows_ssh_prefers_windows_terminal()
    {
        Expect(Plan(ServiceKind.Ssh, 22, true, ["wt", "ssh"]), "/bin/wt", "new-tab", "/bin/ssh", "192.0.2.100");
        Expect(Plan(ServiceKind.Ssh, 2222, true, ["wt", "ssh"], "pi"), "/bin/wt",
            "new-tab", "/bin/ssh", "-p", "2222", "pi@192.0.2.100");
    }

    [Fact]
    public void Windows_without_windows_terminal_runs_ssh_in_its_own_console()
        => Expect(Plan(ServiceKind.Ssh, 22, true, ["ssh"], "root"), "/bin/ssh", "root@192.0.2.100");

    [Fact]
    public void Windows_telnet_uses_putty_then_the_telnet_client()
    {
        Expect(Plan(ServiceKind.Telnet, 23, true, ["putty", "telnet", "wt"], "root"), "/bin/putty", "-telnet", "-P", "23", "192.0.2.100");
        Expect(Plan(ServiceKind.Telnet, 2323, true, ["telnet", "wt"]), "/bin/telnet", "192.0.2.100", "2323");
        Assert.Equal(TerminalError.NoTelnet, Plan(ServiceKind.Telnet, 23, true, ["ssh", "wt"]).Error);
    }

    [Fact]
    public void Missing_ssh_client_is_reported()
    {
        Assert.Equal(TerminalError.NoSsh, Plan(ServiceKind.Ssh, 22, true, ["wt"]).Error);
        Assert.Equal(TerminalError.NoSsh, Plan(ServiceKind.Ssh, 22, false, ["xterm"]).Error);
    }

    [Theory]
    [InlineData("x-terminal-emulator", "-e")]
    [InlineData("gnome-terminal", "--")]
    [InlineData("konsole", "-e")]
    [InlineData("xfce4-terminal", "-x")]
    [InlineData("mate-terminal", "-x")]
    [InlineData("lxterminal", "-e")]
    [InlineData("alacritty", "-e")]
    [InlineData("xterm", "-e")]
    public void Linux_runs_the_client_inside_an_installed_terminal(string terminal, string separator)
    {
        Expect(Plan(ServiceKind.Ssh, 22, false, [terminal, "ssh"], "pi"), "/bin/" + terminal, separator, "/bin/ssh", "pi@192.0.2.100");
        Expect(Plan(ServiceKind.Telnet, 23, false, [terminal, "telnet"]), "/bin/" + terminal, separator, "/bin/telnet", "192.0.2.100", "23");
    }

    [Fact]
    public void Linux_without_a_terminal_or_a_client()
    {
        Expect(Plan(ServiceKind.Ssh, 22, false, ["kitty", "ssh"]), "/bin/kitty", "/bin/ssh", "192.0.2.100");
        Assert.Equal(TerminalError.NoTerminal, Plan(ServiceKind.Ssh, 22, false, ["ssh"]).Error);
        Assert.Equal(TerminalError.NoTelnet, Plan(ServiceKind.Telnet, 23, false, ["xterm"]).Error);
    }

    [Theory]
    [InlineData("-oProxyCommand=calc")]
    [InlineData("a b")]
    [InlineData("a\"b")]
    [InlineData("a'b")]
    [InlineData("x;calc")]
    public void A_dangerous_user_name_is_refused(string user)
    {
        Assert.Equal(TerminalError.BadUser, Plan(ServiceKind.Ssh, 22, true, ["wt", "ssh"], user).Error);
        Assert.Equal(TerminalError.BadUser, Plan(ServiceKind.Ssh, 22, true, ["p"], user, "p", "{user}@{ip}").Error);
        Assert.Null(Plan(ServiceKind.Ssh, 22, false, ["xterm", "ssh"], user).Plan);
    }

    [Fact]
    public void Custom_arguments_are_split_before_the_placeholders_are_filled()
    {
        Expect(Plan(ServiceKind.Ssh, 2222, true, ["mine", "wt", "ssh"], "pi", "mine", "-title \"{ip} port {port}\"  {user}@{ip} \"\""),
            "/bin/mine", "-title", "192.0.2.100 port 2222", "pi@192.0.2.100", "");
        Expect(Plan(ServiceKind.Telnet, 23, false, ["mine"], "", "mine"), "/bin/mine");
    }

    [Theory]
    [InlineData(ServiceKind.Ssh, "-ssh")]
    [InlineData(ServiceKind.Telnet, "-telnet")]
    public void Custom_arguments_can_name_the_protocol(ServiceKind kind, string expected)
        => Expect(Plan(kind, 2222, true, ["putty"], "", "putty", "-{protocol} -P {port}"), "/bin/putty", expected, "-P", "2222");

    [Fact]
    public void Custom_program_problems()
    {
        Assert.Equal(TerminalError.ProgramNotFound, Plan(ServiceKind.Ssh, 22, true, ["ssh"], "", "gone", "{ip}").Error);
        Assert.Equal(TerminalError.BadArguments, Plan(ServiceKind.Ssh, 22, true, ["mine"], "", "mine", "\"{ip}").Error);
        Assert.Equal(TerminalError.UserRequired, Plan(ServiceKind.Ssh, 22, true, ["mine"], "", "mine", "-l {user} {ip}").Error);
    }

    [Theory]
    [InlineData("", new string[0])]
    [InlineData("  a   b ", new[] { "a", "b" })]
    [InlineData("\"C:\\Program Files\\x\" -p", new[] { "C:\\Program Files\\x", "-p" })]
    [InlineData("a\"b c\"d", new[] { "ab cd" })]
    [InlineData("\"say \"\"hi\"\"\"", new[] { "say \"hi\"" })]
    public void Split_handles_quotes(string text, string[] expected) => Assert.Equal(expected, TerminalCommands.Split(text));

    [Fact]
    public void The_process_is_started_without_a_shell()
    {
        var info = SystemTerminal.StartInfo(new LaunchPlan("/bin/ssh", ["-p", "2222", "a b;c"]));
        Assert.False(info.UseShellExecute);
        Assert.Equal("/bin/ssh", info.FileName);
        Assert.Equal(["-p", "2222", "a b;c"], info.ArgumentList);
        Assert.Equal("", info.Arguments);
    }

    [Fact]
    public void The_terminal_starts_the_plan_and_reports_failures()
    {
        var started = new List<LaunchPlan>();
        var terminal = new SystemTerminal(true, Installed("ssh"), started.Add);
        Assert.Equal(TerminalError.None, terminal.Open(ServiceKind.Ssh, Ip, 22, new("", "", "")));
        Assert.Equal("/bin/ssh", Assert.Single(started).Program);
        Assert.Equal(TerminalError.NoTelnet, terminal.Open(ServiceKind.Telnet, Ip, 23, new("", "", "")));
        var broken = new SystemTerminal(true, Installed("ssh"), _ => throw new System.ComponentModel.Win32Exception(5));
        Assert.Equal(TerminalError.LaunchFailed, broken.Open(ServiceKind.Ssh, Ip, 22, new("", "", "")));
    }

    [Fact]
    public void Locator_searches_known_folders_and_absolute_path_entries_only()
    {
        var files = new HashSet<string>
        {
            @"C:\Users\u\AppData\Local\Microsoft\WindowsApps\wt.exe", @"C:\Windows\System32\OpenSSH\ssh.exe",
            @"C:\Program Files\PuTTY\putty.exe", @"D:\tools\mine.exe", @".\planted.exe", @"relative\planted.exe",
        };
        var env = new Dictionary<string, string>
        {
            ["LOCALAPPDATA"] = @"C:\Users\u\AppData\Local", ["SystemRoot"] = @"C:\Windows", ["ProgramFiles"] = @"C:\Program Files",
            ["PATH"] = @".;relative;;""D:\tools""",
        };
        var locator = new TerminalLocator(true, n => env.GetValueOrDefault(n), files.Contains);
        Assert.Equal(@"C:\Users\u\AppData\Local\Microsoft\WindowsApps\wt.exe", locator.Find("wt"));
        Assert.Equal(@"C:\Windows\System32\OpenSSH\ssh.exe", locator.Find("ssh"));
        Assert.Equal(@"C:\Program Files\PuTTY\putty.exe", locator.Find("putty"));
        Assert.Equal(@"D:\tools\mine.exe", locator.Find("mine.exe"));
        Assert.Equal(@"D:\tools\mine.exe", locator.Find(@"D:\tools\mine.exe"));
        Assert.Null(locator.Find("planted"));
        Assert.Null(locator.Find(@"relative\planted.exe"));
        Assert.Null(locator.Find(@"D:\tools\gone.exe"));
    }

    [Fact]
    public void Linux_locator_uses_the_path()
    {
        var locator = new TerminalLocator(false, n => n == "PATH" ? "bin:/usr/bin" : null, p => p is "/usr/bin/ssh" or "bin/ssh");
        Assert.Equal("/usr/bin/ssh", locator.Find("ssh"));
        Assert.Null(locator.Find("telnet"));
    }

    [Fact]
    public void Copied_commands_include_the_user_name()
    {
        ServiceInfo ssh = new(22, ServiceKind.Ssh, true, null), other = new(2222, ServiceKind.Ssh, false, null);
        Assert.Equal("ssh pi@192.0.2.100", ServiceCommands.Command(Ip, ssh, "pi"));
        Assert.Equal("ssh -p 2222 192.0.2.100", ServiceCommands.Command(Ip, other));
        Assert.Equal("ssh 192.0.2.100", ServiceCommands.Command(Ip, ssh, "x;calc"));
    }
}
