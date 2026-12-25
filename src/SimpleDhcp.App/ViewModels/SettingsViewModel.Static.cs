using SimpleDhcp.Core.Arp;

namespace SimpleDhcp.App.ViewModels;

/// <summary>고정 IP 장비를 찾을 대역.</summary>
public sealed partial class SettingsViewModel
{
    private const int SecondsPerSubnet = 7;
    private static readonly char[] SubnetSeparators = [',', ';', ' ', '\t', '\r', '\n'];
    private string _subnets = "";

    /// <summary>비우면 기본 목록이다.</summary>
    public string Subnets
    {
        get => _subnets;
        set
        {
            if (Set(ref _subnets, value ?? "")) Raise(nameof(SubnetsTime));
        }
    }

    public string SubnetsPlaceholder => string.Join(", ", StaticSubnets.Default);
    public string SubnetsError { get; private set; } = "";

    public string SubnetsTime
    {
        get
        {
            var count = Parts().Length is var typed and > 0 ? typed : StaticSubnets.Default.Count;
            return L.Format("set_static_time", count, count * SecondsPerSubnet);
        }
    }

    private string[] Parts() => Subnets.Split(SubnetSeparators, StringSplitOptions.RemoveEmptyEntries);

    private void LoadSubnets(IReadOnlyList<string> saved)
        => _subnets = saved.SequenceEqual(StaticSubnets.Default) ? "" : string.Join(Environment.NewLine, saved);

    /// <summary>저장할 목록. 잘못되었으면 SubnetsError를 채우고 빈 목록을 돌려준다.</summary>
    private List<string> CheckSubnets()
    {
        SubnetsError = "";
        var parts = Parts();
        if (parts.Length == 0) return [.. StaticSubnets.Default];
        if (StaticSubnets.TryParse(parts, out var networks)) return networks.Select(n => $"{n}/24").ToList();
        SubnetsError = L.Get("set_static_error");
        return [];
    }
}
