using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

internal static class PacketFilter
{
    private const int HeaderLength = 240;

    /// <summary>
    /// 이더넷 장비의 요청만 받는다. Windows의 자동 IP 설정이 켜져 있어 PC 자신의 요청도 들어오므로 chaddr로 거른다.
    /// </summary>
    public static bool Accept(ReadOnlySpan<byte> data, IReadOnlySet<MacAddress> ownMacs)
    {
        if (data.Length < HeaderLength || data[0] != 1 || data[1] != 1 || data[2] != 6) return false;
        var mac = MacAddress.FromBytes(data.Slice(28, 6));
        return mac.IsUnicastDevice && !ownMacs.Contains(mac);
    }
}

/// <summary>
/// 두 소켓이 같은 브로드캐스트를 함께 받을 수 있어, 다른 소켓에서 곧바로 다시 온 같은 자료는 버린다.
/// </summary>
internal sealed class DuplicateFilter(TimeProvider time)
{
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(300);
    private readonly Lock _gate = new();
    private readonly List<(int Source, byte[] Data, long At)> _recent = [];

    public bool Add(int source, byte[] data)
    {
        lock (_gate)
        {
            _recent.RemoveAll(r => time.GetElapsedTime(r.At) > Window);
            var index = _recent.FindIndex(r => r.Source != source && r.Data.AsSpan().SequenceEqual(data));
            if (index >= 0)
            {
                _recent.RemoveAt(index);
                return false;
            }
            if (_recent.Count >= 32) _recent.RemoveAt(0);
            _recent.Add((source, data, time.GetTimestamp()));
            return true;
        }
    }
}
