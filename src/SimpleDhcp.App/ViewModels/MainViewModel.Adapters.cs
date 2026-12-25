using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Storage;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.ViewModels;

/// <summary>어댑터 목록, 고르기, 어댑터별 PC의 IP(설계 15장).</summary>
public sealed partial class MainViewModel
{
    /// <summary>고른 어댑터. 지금 없는 것(USB 랜)도 남는다.</summary>
    private List<string> _wanted = [];
    /// <summary>사용자가 이번 실행에서 직접 골랐다. 그 뒤에는 기본 선택을 넣지 않는다.</summary>
    private bool _touched;
    private bool _showVirtual;
    /// <summary>직접 입력한 PC의 IP와 접두사. 어댑터 ID별이다.</summary>
    private readonly Dictionary<string, (string Address, string Prefix)> _typed = [];
    /// <summary>한 번이라도 본 어댑터의 이름. 없어진 어댑터의 알림에도 이름을 쓴다.</summary>
    private readonly Dictionary<string, string> _names = [];

    /// <summary>동작 중에 뽑힌, 실패한 어댑터의 줄. 다시 꽂으면 [다시 시도]가 남아 있게 한다.</summary>
    private readonly Dictionary<string, AdapterItem> _parted = [];
    private int _listRequest, _listApplied;

    private void InitializeAdapters()
    {
        _data.Settings.Migrate();
        _wanted = [.. _data.Settings.SelectedAdapters];
    }

    private AdapterItem? Row(string? id) => id is null ? null : Adapters.FirstOrDefault(a => a.Id == id);
    private IEnumerable<AdapterItem> CheckedRows => Adapters.Where(a => a.Checked);
    internal string NameOf(string id) => _names.GetValueOrDefault(id, id);

    // ---- 고르기 ----

    /// <summary>고른 것 가운데 첫째. 값을 넣으면 그 어댑터 하나만 고른다.</summary>
    public AdapterItem? SelectedAdapter
    {
        get => CheckedRows.FirstOrDefault();
        set
        {
            if (value is null || (value.Checked && CheckedRows.Count() == 1)) return;
            foreach (var row in Adapters) row.Checked = row == value;
            SelectionChanged();
        }
    }

    internal void SetChecked(AdapterItem row, bool value)
    {
        // 동작 중에는 바꿀 수 없다
        if (!CanEditNetwork || row.Checked == value)
        {
            row.Refresh();
            return;
        }
        row.Checked = value;
        if (!value) ClearRowErrors(row);
        SelectionChanged();
    }

    private void SelectionChanged()
    {
        _touched = true;
        var listed = Adapters.Select(a => a.Id).ToHashSet();
        _wanted = [.. _wanted.Where(id => !listed.Contains(id)), .. CheckedRows.Select(a => a.Id)];
        _data.Settings.SelectedAdapters = _wanted.TakeLast(AppSettings.MaxAdapters).ToList();
        Changed();
        ApplyAddresses();
        UpdateSpeed();
        RaiseState();
    }

    public bool ShowVirtual
    {
        get => _showVirtual;
        set
        {
            _showVirtual = value;
            RaiseState();
        }
    }

    /// <summary>접어 둘 가상 어댑터가 있다.</summary>
    public bool HasVirtualToggle => !IsActive && Adapters.Any(a => a.Info.IsVirtual && !a.Checked);
    public string VirtualToggleText => _showVirtual ? L.VirtualHide
        : string.Format(CultureInfo.InvariantCulture, L.VirtualShow, Adapters.Count(a => a.Info.IsVirtual && !a.Checked));

    internal bool IsShown(AdapterItem row) => IsActive
        ? row.Checked || IsRowActive(row.Id) || row.Errors.Count > 0
        : !row.Info.IsVirtual || _showVirtual || row.Checked;

    // ---- 목록 ----

    private void OnAdaptersChanged() => _deps.Post(() => _ = RefreshAdaptersAsync());

    public async Task RefreshAdaptersAsync()
    {
        IReadOnlyList<AdapterInfo> list;
        var request = ++_listRequest;
        try
        {
            // OS 명령을 쓰는 곳이 있어 화면 스레드 밖에서 읽는다
            list = await Task.Run(_deps.Adapters.GetAdapters);
        }
        catch (Exception e)
        {
            Trace.TraceWarning("Cannot list adapters: {0}", e.Message);
            return;
        }
        // 늦게 끝난 옛 요청의 목록은 버린다
        if (_disposed || request < _listApplied) return;
        _listApplied = request;
        ApplyAdapters(list);
    }

    private void ApplyAdapters(IReadOnlyList<AdapterInfo> list)
    {
        var first = Adapters.Count == 0;
        var present = list.OrderBy(a => a.IsVirtual).ThenByDescending(a => a.IsWired).ThenByDescending(a => a.IsUp)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var rows = present.Select(info =>
        {
            _names[info.Id] = info.Name;
            var row = Row(info.Id) ?? (_parted.Remove(info.Id, out var back) ? back : new AdapterItem(this, info));
            row.Info = WithoutTemporary(info);
            row.Missing = false;
            return row;
        }).ToList();
        // 동작 중인 어댑터는 잠깐 사라져도 줄을 남긴다. 사라진 어댑터의 실패 이유는 위의 알림에 남는다
        foreach (var gone in Adapters.Where(a => !rows.Contains(a) && IsRowActive(a.Id)))
        {
            gone.Missing = true;
            rows.Add(gone);
        }
        if (IsActive)
            foreach (var gone in Adapters.Where(a => !rows.Contains(a) && a.Checked && a.Errors.Count > 0))
                _parted[gone.Id] = gone;
        if (!rows.SequenceEqual(Adapters))
        {
            Adapters.Clear();
            foreach (var row in rows) Adapters.Add(row);
        }
        // 동작 중에는 새로 나타난 어댑터를 고른 것처럼 보이지 않는다
        if (first || !IsActive) ApplyChoice();
        ApplyAddresses();
        UpdateSpeed();
        RaiseState();
    }

    private void ApplyChoice()
    {
        var present = Adapters.Where(a => !a.Missing).ToList();
        var chosen = present.Where(a => _wanted.Contains(a.Id)).ToList();
        // 처음에는 하나만 고른다. 저장해 둔 것은 바꾸지 않는다
        if (chosen.Count == 0 && !_touched && present.Count > 0) chosen.Add(present[0]);
        foreach (var row in Adapters) row.Checked = chosen.Contains(row);
    }

    internal string Describe(AdapterInfo a)
        => $"{a.Name} ({(a.IsVirtual ? L.Virtual : a.IsWired ? L.Wired : L.Wireless)} · {(a.IsUp ? L.Up : L.Down)})";

    // ---- PC의 IP ----

    /// <summary>첫째로 고른 어댑터의 PC IP.</summary>
    public string AddressText
    {
        get => SelectedAdapter?.Address ?? "";
        set
        {
            if (SelectedAdapter is { } row) row.AddressText = value;
        }
    }

    public string PrefixText
    {
        get => SelectedAdapter?.Prefix ?? "24";
        set
        {
            if (SelectedAdapter is { } row) row.PrefixText = value;
        }
    }

    internal static AdapterInfo? StaticAddress(AdapterInfo? a)
        => a is { Origin: AddressOrigin.Static, Address: not null } ? a : null;

    internal bool CanEditRowAddress(AdapterItem row)
        => !IsRowActive(row.Id) && !_restoring && StaticAddress(row.Info) is null;

    internal void Type(AdapterItem row, string address, string prefix)
    {
        if (row.Address == address && row.Prefix == prefix) return;
        var editable = CanEditRowAddress(row);
        row.Address = address;
        row.Prefix = prefix;
        if (!editable)
        {
            row.Refresh();
            return;
        }
        _typed[row.Id] = (address, prefix);
        // 고친 값에 대해서는 앞의 실패 이유가 맞지 않는다
        ClearRowErrors(row);
        // 자동으로 고른 다른 어댑터의 대역은 비켜난다
        ApplyAddresses();
        RaiseState();
    }

    internal static IPAddress? ParseAddress(string? text)
        => IPAddress.TryParse(text?.Trim(), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
           && ip.ToString() == text!.Trim() ? ip : null;

    /// <summary>줄에 있는 PC의 IP와 접두사. 쓸 수 없는 값이면 null.</summary>
    internal static (IPAddress Address, int Prefix)? ServerSetting(AdapterItem row)
        => ServerSetting(row.Address, row.Prefix);

    private static (IPAddress Address, int Prefix)? ServerSetting(string address, string prefix)
        => ParseAddress(address) is { } ip
           && int.TryParse(prefix.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var length)
           && length is >= 8 and <= 30 ? (ip, length) : null;

    /// <summary>
    /// 저장된 어댑터 설정의 사본. 저장된 것이 없으면 빈 설정이다.
    /// 어댑터를 적지 않은 예전 설정의 부여 범위는 어느 어댑터에나 쓴다.
    /// </summary>
    internal AdapterSettings SavedSettings(string id)
    {
        var s = _data.Settings;
        var saved = s.Find(id);
        if (saved is null && s.Adapters.Count == 0 && s.AdapterId.Length == 0)
            saved = new AdapterSettings { PoolFirst = s.PoolFirst, PoolLast = s.PoolLast };
        return new AdapterSettings
        {
            Id = id,
            Address = saved?.Address ?? "",
            PrefixLength = saved?.PrefixLength ?? 24,
            PoolFirst = saved?.PoolFirst ?? "",
            PoolLast = saved?.PoolLast ?? "",
        };
    }

    private static bool IsLinkLocal(IPAddress address) => address.GetAddressBytes() is [169, 254, ..];

    /// <summary>PC의 다른 어댑터가 지금 쓰는 대역.</summary>
    private IEnumerable<(AdapterItem Row, IPAddress Address, int Prefix)> OtherPcSubnets(AdapterItem row)
        => Adapters.Where(a => a != row && !a.Missing && a.Info.Address is { AddressFamily: AddressFamily.InterNetwork } used
                               && !IsLinkLocal(used) && a.Info.PrefixLength is > 0 and <= 32)
            .Select(a => (a, a.Info.Address!, a.Info.PrefixLength));

    /// <summary>
    /// 줄마다 PC의 IP를 정한다. 고정 IP, 직접 입력, 저장된 값, 자동 제안 순서이며
    /// 저장값과 제안은 함께 켤 어댑터와 PC의 다른 어댑터를 피한다.
    /// </summary>
    private void ApplyAddresses()
    {
        var taken = new List<(AdapterItem Row, IPAddress Address, int Prefix)>();
        void Take(AdapterItem row)
        {
            if ((row.Checked || IsRowActive(row.Id)) && ServerSetting(row) is { } set) taken.Add((row, set.Address, set.Prefix));
        }

        var free = new List<AdapterItem>();
        foreach (var row in Adapters)
        {
            // 동작 중에는 PC에 넣은 주소가 고정 IP처럼 보일 수 있어 건드리지 않는다
            if (IsRowActive(row.Id)) Take(row);
            else if (StaticAddress(row.Info) is { } fixedAddress)
            {
                row.Address = fixedAddress.Address!.ToString();
                row.Prefix = fixedAddress.PrefixLength.ToString(CultureInfo.InvariantCulture);
                Take(row);
            }
            else if (_typed.TryGetValue(row.Id, out var typed))
            {
                (row.Address, row.Prefix) = typed;
                Take(row);
            }
            else free.Add(row);
        }
        foreach (var row in free.OrderByDescending(r => r.Checked))
        {
            var used = OtherPcSubnets(row).Concat(taken.Where(t => t.Row != row)).Select(t => (t.Address, t.Prefix)).ToList();
            var saved = SavedSettings(row.Id);
            if (ParseAddress(saved.Address) is { } address
                && !used.Any(u => Ipv4.Overlaps(address, saved.PrefixLength, u.Address, u.Prefix)))
            {
                row.Address = saved.Address;
                row.Prefix = saved.PrefixLength.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                row.Address = DhcpConfigRules.SuggestServer(used).ToString();
                row.Prefix = "24";
            }
            Take(row);
        }
    }
}
