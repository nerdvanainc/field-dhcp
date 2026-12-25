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

/// <summary>어댑터 하나의 부여 범위.</summary>
public sealed class PoolRow(UiText l, string adapterId, string name, bool showName) : ObservableObject
{
    public UiText L { get; internal set; } = l;
    public string AdapterId => adapterId;
    public string Name => name;
    public bool ShowName => showName;
    private string _first = "", _last = "";
    public string First { get => _first; set => Set(ref _first, value ?? ""); }
    public string Last { get => _last; set => Set(ref _last, value ?? ""); }
    public string Error { get; internal set; } = "";
    public bool HasError => Error.Length > 0;
    internal void Refresh() => Raise("");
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
        var chosen = main.Adapters.Where(a => a.IsChecked).ToList();
        foreach (var adapter in chosen)
        {
            var saved = main.SavedSettings(adapter.Id);
            Pools.Add(new PoolRow(L, adapter.Id, adapter.Name, chosen.Count > 1) { First = saved.PoolFirst, Last = saved.PoolLast });
        }
        LeaseMinutes = s.LeaseMinutes.ToString(CultureInfo.InvariantCulture);
        SendGateway = s.SendGateway;
        TimeServer = s.TimeServer;
        _tftp = s.Tftp;
        _tftpFolder = s.TftpFolder;
        TftpAllowWrite = s.TftpAllowWrite;
        _bootFile = s.BootFile;
        // 켜 둔 폴더가 그 사이에 없어졌으면 열자마자 알린다
        if (s.Tftp) TftpFolderError = CheckTftpFolder();
        Dns = string.Join(", ", s.Dns);
        Ports = s.Ports;
        Concurrency = s.ScanConcurrency.ToString(CultureInfo.InvariantCulture);
        NotifySound = s.NotifySound;
        LoadSubnets(s.StaticSubnets);
        SshUser = s.SshUser;
        TerminalProgram = s.TerminalProgram;
        TerminalArguments = s.TerminalArguments;
        LanguageIndex = s.Language switch { "ko" => 1, "en" => 2, _ => 0 };
        LoadReservations(main.Data.Reservations);
    }

    /// <summary>창에 보인 예약. 저장할 때 이것과 달라진 것만 지금의 예약에 적용한다.</summary>
    private Dictionary<string, string> _shown = [];

    private void LoadReservations(IReadOnlyDictionary<string, string> reservations)
    {
        _shown = new(reservations);
        Reservations.Clear();
        foreach (var (mac, address) in reservations.OrderBy(p => p.Value, StringComparer.Ordinal))
            Reservations.Add(new ReservationRow(L) { Mac = mac, Address = address });
    }

    public UiText L => _main.L;
    /// <summary>부여 범위는 고른 어댑터마다 따로 둔다.</summary>
    public ObservableCollection<PoolRow> Pools { get; } = [];
    public bool HasNoPools => Pools.Count == 0;
    /// <summary>첫째 어댑터의 범위.</summary>
    public string PoolFirst { get => Pools.FirstOrDefault()?.First ?? ""; set { if (Pools.FirstOrDefault() is { } row) row.First = value; } }
    public string PoolLast { get => Pools.FirstOrDefault()?.Last ?? ""; set { if (Pools.FirstOrDefault() is { } row) row.Last = value; } }
    public string LeaseMinutes { get; set; }
    public bool SendGateway { get; set; }
    public string Dns { get; set; }
    public bool TimeServer { get; set; }
    public bool ShowTimeServiceNote => _main.PausesTimeService;

    private bool _tftp;
    private string _tftpFolder, _bootFile;
    public bool Tftp
    {
        get => _tftp;
        set { if (Set(ref _tftp, value)) Raise(nameof(BootNeedsTftp)); }
    }
    public string TftpFolder { get => _tftpFolder; set => Set(ref _tftpFolder, value ?? ""); }
    public bool TftpAllowWrite { get; set; }
    public string BootFile
    {
        get => _bootFile;
        set { if (Set(ref _bootFile, value ?? "")) Raise(nameof(BootNeedsTftp)); }
    }
    /// <summary>이름을 적었지만 TFTP가 꺼져 있어 알리지 않는다.</summary>
    public bool BootNeedsTftp => !Tftp && BootFile.Trim().Length > 0;
    public string TftpFolderError { get; private set; } = "";
    public string BootFileError { get; private set; } = "";

    private string CheckTftpFolder()
        => Core.Tftp.TftpRootRules.Check(TftpFolder.Trim()) is { } code ? Strings.Get("tftp-folder." + code, L.Language) : "";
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

    public string PoolError => Pools.FirstOrDefault(p => p.HasError)?.Error ?? "";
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
        foreach (var pool in Pools) pool.Error = CheckPool(pool);
        LeaseError = Number(LeaseMinutes, 1, 7 * 24 * 60, out var lease) ? "" : L.ErrLease;
        ConcurrencyError = Number(Concurrency, 1, 256, out var concurrency) ? "" : L.ErrConcurrency;
        var dns = Dns.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries);
        DnsError = dns.Length <= MaxDns && dns.All(d => MainViewModel.ParseAddress(d) is not null) ? "" : L.ErrDns;
        var ports = Ports.Trim();
        PortsError = ports.Length == 0 || KnownPorts.TryParseList(ports, out _) ? "" : L.ErrPorts;
        var subnets = CheckSubnets();
        var typed = new Dictionary<string, string>();
        ReservationError = CheckReservations(typed);
        var reservations = new Dictionary<string, string>();
        if (ReservationError.Length == 0) ReservationError = Merge(typed, reservations);
        var user = SshUser.Trim();
        SshUserError = Core.Services.SshUser.IsValid(user) ? "" : L.ErrSshUser;
        var program = TerminalProgram.Trim();
        // 상대 경로는 어느 폴더의 파일인지 알 수 없어 받지 않는다
        TerminalProgramError = program.IndexOfAny(['/', '\\']) < 0 || Path.IsPathFullyQualified(program) ? "" : L.ErrTerminalProgram;
        var arguments = TerminalArguments.Trim();
        TerminalArgumentsError = TerminalCommands.Split(arguments) is not null && (arguments.Length == 0 || program.Length > 0)
            ? "" : L.ErrTerminalArgs;

        // 끈 상태에서는 폴더가 없어도 다른 설정을 저장할 수 있다
        TftpFolderError = Tftp ? CheckTftpFolder() : "";
        var boot = BootFile.Trim();
        BootFileError = boot.Length == 0 || DhcpConfigRules.IsBootFile(boot) ? "" : Rule("boot-file");

        var ok = new[] { TftpFolderError, BootFileError, PoolError, LeaseError, ConcurrencyError, DnsError, PortsError, ReservationError,
            SshUserError, TerminalProgramError, TerminalArgumentsError, SubnetsError }.All(e => e.Length == 0);
        if (!ok)
        {
            StatusText = "";
            foreach (var pool in Pools) pool.Refresh();
            Raise("");
            return false;
        }

        var s = _main.Data.Settings;
        foreach (var pool in Pools)
        {
            var entry = _main.SavedSettings(pool.AdapterId);
            entry.PoolFirst = pool.First.Trim();
            entry.PoolLast = pool.Last.Trim();
            s.Upsert(entry);
        }
        // 옛 실행 파일이 읽는 값
        if (Pools.FirstOrDefault() is { } primary) (s.PoolFirst, s.PoolLast) = (primary.First.Trim(), primary.Last.Trim());
        s.LeaseMinutes = lease;
        s.SendGateway = SendGateway;
        s.TimeServer = TimeServer;
        s.Tftp = Tftp;
        s.TftpFolder = TftpFolder.Trim();
        s.TftpAllowWrite = TftpAllowWrite;
        s.BootFile = boot;
        s.Dns = dns.Distinct().ToList();
        s.Ports = ports;
        s.ScanConcurrency = concurrency;
        s.NotifySound = NotifySound;
        s.StaticSubnets = subnets;
        s.SshUser = user;
        s.TerminalProgram = program;
        s.TerminalArguments = arguments;
        s.Language = LanguageIndex switch { 1 => "ko", 2 => "en", _ => "auto" };
        _main.Data.Reservations = reservations;
        // 창은 열린 채이므로 합친 결과를 보여 주고 다음 저장의 기준으로 삼는다
        LoadReservations(reservations);
        _ = _main.SettingsSavedAsync();

        NeedsRestart = _main.NeedsRestart;
        StatusText = NeedsRestart ? L.SetNextStart : L.SetSaved;
        foreach (var row in Reservations) row.L = L;
        foreach (var pool in Pools)
        {
            pool.L = L;
            pool.Refresh();
        }
        Raise("");
        return true;
    }

    private static bool Number(string text, int min, int max, out int value)
        => int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;

    private DhcpServerConfig? Base(string adapterId)
        => _main.Adapters.FirstOrDefault(r => r.Id == adapterId) is { } row && MainViewModel.ServerSetting(row) is { } server
            ? DhcpConfigRules.CreateDefault(server.Address, server.Prefix) : null;

    private string CheckPool(PoolRow row)
    {
        var first = row.First.Trim();
        var last = row.Last.Trim();
        if (first.Length == 0 && last.Length == 0) return "";
        if (first.Length == 0 || last.Length == 0) return L.ErrPoolBoth;
        if (MainViewModel.ParseAddress(first) is not { } from || MainViewModel.ParseAddress(last) is not { } to)
            return L.ErrAddress;
        if (Ipv4.ToUInt(from) > Ipv4.ToUInt(to)) return Rule("pool-order");
        var saved = _main.SavedSettings(row.AdapterId);
        // 다른 대역에서 저장해 둔 값을 건드리지 않았으면 다른 설정의 저장을 막지 않는다
        if (first == saved.PoolFirst && last == saved.PoolLast) return "";
        return Base(row.AdapterId) is { } config && DhcpConfigRules.Validate(config with { PoolFirst = from, PoolLast = to }) is { } code
            ? Rule(code) : "";
    }

    private string CheckReservations(Dictionary<string, string> result)
    {
        if (Reservations.Count > MaxReservations) return TooMany();
        var used = new HashSet<string>();
        foreach (var row in Reservations)
        {
            var macText = row.Mac.Trim();
            var addressText = row.Address.Trim();
            if (macText.Length == 0 && addressText.Length == 0) continue;
            if (!MacAddress.TryParse(macText, out var mac) || !mac.IsUnicastDevice) return L.Format("err_mac", macText);
            if (MainViewModel.ParseAddress(addressText) is not { } address) return L.Format("err_row", mac, L.ErrAddress);
            if (result.ContainsKey(mac.ToString()) || !used.Add(addressText)) return L.Format("err_duplicate", mac + " " + addressText);
            var unchanged = _shown.TryGetValue(mac.ToString(), out var saved) && saved == addressText;
            if (!unchanged && ReservationRule(mac, address) is { } code) return L.Format("err_row", mac, Rule(code));
            result[mac.ToString()] = addressText;
        }
        return "";
    }

    /// <summary>
    /// 지금의 예약에 창에서 더하거나 바꾸거나 지운 것만 적용한다. 창을 연 뒤 카드에서 한 것은 남고,
    /// 같은 MAC을 양쪽에서 바꿨으면 창의 값이 이긴다.
    /// </summary>
    private string Merge(Dictionary<string, string> typed, Dictionary<string, string> result)
    {
        foreach (var (mac, address) in _main.Data.Reservations) result[mac] = address;
        foreach (var mac in _shown.Keys.Where(m => !typed.ContainsKey(m))) result.Remove(mac);
        foreach (var (mac, address) in typed)
            if (!_shown.TryGetValue(mac, out var shown) || shown != address) result[mac] = address;
        if (result.Count > MaxReservations) return TooMany();
        var twice = result.GroupBy(p => p.Value).FirstOrDefault(g => g.Count() > 1);
        // 창에 없는 예약과 겹칠 수 있어 양쪽의 MAC을 모두 적는다
        return twice is null ? ""
            : L.Format("err_duplicate", string.Join(", ", twice.Select(p => p.Key)) + " " + twice.Key);
    }

    private string TooMany() => CodeText.Error("too-many-reservations", ["256"], L.Language).Text;

    /// <summary>고른 어댑터 어느 대역에도 쓸 수 없으면 그 이유. 대역이 든 어댑터의 것을 먼저 고른다.</summary>
    private string? ReservationRule(MacAddress mac, IPAddress address)
    {
        var rules = Pools.Select(p => Base(p.AdapterId)).OfType<DhcpServerConfig>()
            .OrderByDescending(c => Ipv4.SameSubnet(address, c.ServerAddress, c.PrefixLength))
            .Select(c => DhcpConfigRules.Validate(c with { Reservations = new Dictionary<MacAddress, IPAddress> { [mac] = address } }))
            .ToList();
        return rules.Count == 0 || rules.Contains(null) ? null : rules[0];
    }

    private string Rule(string code) => Strings.Get("config." + code, L.Language);
}
