using System.Security.Cryptography;

namespace SimpleDhcp.Platform;

/// <summary>
/// 같은 망 검사(설계 15장). 시작하려는 어댑터가 보낸 검사 요청(DISCOVER)의 xid가 이미 동작 중인 다른 어댑터의
/// 수신에 보이면 두 어댑터는 같은 망에 있다. 우리 MAC의 요청은 버리므로 다른 DHCP 서버 검사로는 잡히지 않는다.
/// </summary>
internal sealed class NetworkProbes
{
    private readonly Lock _gate = new();
    private readonly Dictionary<uint, Watch> _watches = [];

    /// <summary>시작 하나가 끝날 때까지 쥔다. 검사 요청의 재전송과 늦은 도착도 그동안 모인다.</summary>
    internal sealed class Watch(NetworkProbes owner, uint xid, string adapterId) : IDisposable
    {
        private volatile string? _seenOn;

        public uint Xid => xid;
        public string AdapterId => adapterId;
        /// <summary>요청이 보인 다른 어댑터의 이름. 없으면 null.</summary>
        public string? SeenOn { get => _seenOn; set => _seenOn = value; }

        public void Dispose()
        {
            lock (owner._gate) owner._watches.Remove(xid);
        }
    }

    public Watch Begin(string adapterId)
    {
        lock (_gate)
        {
            uint xid;
            do xid = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4));
            while (_watches.ContainsKey(xid));
            return _watches[xid] = new Watch(this, xid, adapterId);
        }
    }

    public void Seen(uint xid, string adapterId, string adapterName)
    {
        lock (_gate)
            if (_watches.TryGetValue(xid, out var watch) && watch.AdapterId != adapterId)
                watch.SeenOn ??= adapterName;
    }
}
