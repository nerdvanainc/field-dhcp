using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using SimpleDhcp.App.Services;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Services;
using SimpleDhcp.Core.Text;

namespace SimpleDhcp.App.ViewModels;

public sealed class ReservationRow(UiText l) : ObservableObject
{
    public UiText L { get; internal set; } = l;
    private string _mac = "", _address = "";
    public string Mac { get => _mac; set => Set(ref _mac, value ?? ""); }
    public string Address { get => _address; set => Set(ref _address, value ?? ""); }
}

/// <summary>설정 창. [저장]을 눌러야 반영하며, 모든 칸을 검증한 뒤에 한 번에 쓴다.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private const int MaxReservations = 256, MaxDns = 8;
    private readonly MainViewModel _main;

    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        var s = main.Data.Settings;
        PoolFirst = s.PoolFirst;
        PoolLast = s.PoolLast;
        LeaseMinutes = s.LeaseMinutes.ToString(CultureInfo.InvariantCulture);
        SendGateway = s.SendGateway;
        Dns = string.Join(", ", s.Dns);
        Ports = s.Ports;
        Concurrency = s.ScanConcurrency.ToString(CultureInfo.InvariantCulture);
        NotifySound = s.NotifySound;
        SshUser = s.SshUser;
        TerminalProgram = s.TerminalProgram;
        TerminalArguments = s.TerminalArguments;
        LanguageIndex = s.Language switch { "ko" => 1, "en" => 2, _ => 0 };
        foreach (var (mac, address) in main.Data.Reservations.OrderBy(p => p.Value, StringComparer.Ordinal))
            Reservations.Add(new ReservationRow(L) { Mac = mac, Address = address });
    }

    public UiText L => _main.L;
    public string PoolFirst { get; set; }
    public string PoolLast { get; set; }
    public string LeaseMinutes { get; set; }
    public bool SendGateway { get; set; }
    public string Dns { get; set; }
    public string Ports { get; set; }
    public string PortsHint => string.Join(",", KnownPorts.Default);
    public string Concurrency { get; set; }
    public bool NotifySound { get; set; }
    public string SshUser { get; set; }
    public string TerminalProgram { get; set; }
    public string TerminalArguments { get; set; }
    public string SshUserError { get; private set; } = "";
    public string TerminalProgramError { get; private set; } = "";
    public string TerminalArgumentsError { get; private set; } = "";
    public int LanguageIndex { get; set; }
    public IReadOnlyList<string> Languages => [L.SetAuto, "한국어", "English"];
    public ObservableCollection<ReservationRow> Reservations { get; } = [];

    public string PoolError { get; private set; } = "";
    public string LeaseError { get; private set; } = "";
    public string DnsError { get; private set; } = "";
    public string PortsError { get; private set; } = "";
    public string ConcurrencyError { get; private set; } = "";
    public string ReservationError { get; private set; } = "";
    public string StatusText { get; private set; } = "";
    /// <summary>저장한 것 가운데 다음 시작부터 반영되는 것이 있다.</summary>
    public bool NeedsRestart { get; private set; }

    public void AddReservation() => Reservations.Add(new ReservationRow(L));
    public void RemoveReservation(ReservationRow row) => Reservations.Remove(row);
    public void TestSound() => _main.TestSound();

    public bool Save()
    {
        var first = PoolFirst.Trim();
        var last = PoolLast.Trim();
        PoolError = CheckPool(first, last);
        LeaseError = Number(LeaseMinutes, 1, 7 * 24 * 60, out var lease) ? "" : L.ErrLease;
        ConcurrencyError = Number(Concurrency, 1, 256, out var concurrency) ? "" : L.ErrConcurrency;
        var dns = Dns.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries);
        DnsError = dns.Length <= MaxDns && dns.All(d => MainViewModel.ParseAddress(d) is not null) ? "" : L.ErrDns;
        var ports = Ports.Trim();
        PortsError = ports.Length == 0 || KnownPorts.TryParseList(ports, out _) ? "" : L.ErrPorts;
        var reservations = new Dictionary<string, string>();
        ReservationError = CheckReservations(reservations);
        var user = SshUser.Trim();
        SshUserError = Core.Services.SshUser.IsValid(user) ? "" : L.ErrSshUser;
        var program = TerminalProgram.Trim();
        // 상대 경로는 어느 폴더의 파일인지 알 수 없어 받지 않는다
        TerminalProgramError = program.IndexOfAny(['/', '\\']) < 0 || Path.IsPathFullyQualified(program) ? "" : L.ErrTerminalProgram;
        var arguments = TerminalArguments.Trim();
        TerminalArgumentsError = TerminalCommands.Split(arguments) is not null && (arguments.Length == 0 || program.Length > 0)
            ? "" : L.ErrTerminalArgs;

        var ok = new[] { PoolError, LeaseError, ConcurrencyError, DnsError, PortsError, ReservationError,
            SshUserError, TerminalProgramError, TerminalArgumentsError }.All(e => e.Length == 0);
        if (!ok)
        {
            StatusText = "";
            Raise("");
            return false;
        }

        var s = _main.Data.Settings;
        s.PoolFirst = first;
        s.PoolLast = last;
        s.LeaseMinutes = lease;
        s.SendGateway = SendGateway;
        s.Dns = dns.Distinct().ToList();
        s.Ports = ports;
        s.ScanConcurrency = concurrency;
        s.NotifySound = NotifySound;
        s.SshUser = user;
        s.TerminalProgram = program;
        s.TerminalArguments = arguments;
        s.Language = LanguageIndex switch { 1 => "ko", 2 => "en", _ => "auto" };
        _main.Data.Reservations = reservations;
        _ = _main.SettingsSavedAsync();

        NeedsRestart = _main.NeedsRestart;
        StatusText = NeedsRestart ? L.SetNextStart : L.SetSaved;
        foreach (var row in Reservations) row.L = L;
        Raise("");
        return true;
    }

    private static bool Number(string text, int min, int max, out int value)
        => int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;

    private DhcpServerConfig? Base()
        => _main.ServerSetting is { } server ? DhcpConfigRules.CreateDefault(server.Address, server.Prefix) : null;

    private string CheckPool(string first, string last)
    {
        if (first.Length == 0 && last.Length == 0) return "";
        if (first.Length == 0 || last.Length == 0) return L.ErrPoolBoth;
        if (MainViewModel.ParseAddress(first) is not { } from || MainViewModel.ParseAddress(last) is not { } to)
            return L.ErrAddress;
        if (Ipv4.ToUInt(from) > Ipv4.ToUInt(to)) return Rule("pool-order");
        var s = _main.Data.Settings;
        // 다른 대역에서 저장해 둔 값을 건드리지 않았으면 다른 설정의 저장을 막지 않는다
        if (first == s.PoolFirst && last == s.PoolLast) return "";
        return Base() is { } config && DhcpConfigRules.Validate(config with { PoolFirst = from, PoolLast = to }) is { } code
            ? Rule(code) : "";
    }

    private string CheckReservations(Dictionary<string, string> result)
    {
        if (Reservations.Count > MaxReservations) return CodeText.Error("too-many-reservations", ["256"], L.Language).Text;
        var used = new HashSet<string>();
        foreach (var row in Reservations)
        {
            var macText = row.Mac.Trim();
            var addressText = row.Address.Trim();
            if (macText.Length == 0 && addressText.Length == 0) continue;
            if (!MacAddress.TryParse(macText, out var mac) || !mac.IsUnicastDevice) return L.Format("err_mac", macText);
            if (MainViewModel.ParseAddress(addressText) is not { } address) return L.Format("err_row", mac, L.ErrAddress);
            if (result.ContainsKey(mac.ToString()) || !used.Add(addressText)) return L.Format("err_duplicate", mac + " " + addressText);
            var unchanged = _main.Data.Reservations.TryGetValue(mac.ToString(), out var saved) && saved == addressText;
            if (!unchanged && Base() is { } config)
            {
                var one = config with { Reservations = new Dictionary<MacAddress, IPAddress> { [mac] = address } };
                if (DhcpConfigRules.Validate(one) is { } code) return L.Format("err_row", mac, Rule(code));
            }
            result[mac.ToString()] = addressText;
        }
        return "";
    }

    private string Rule(string code) => Strings.Get("config." + code, L.Language);
}
