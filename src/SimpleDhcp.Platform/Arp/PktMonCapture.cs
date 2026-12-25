using System.Buffers.Binary;
using System.Threading.Channels;
using SimpleDhcp.Core;

namespace SimpleDhcp.Platform;

/// <summary>수집된 이더넷 패킷 하나. GroupId는 같은 패킷이 여러 지점에서 보일 때 같다. 0이면 모른다.</summary>
internal sealed record PktMonPacket(ulong GroupId, uint ComponentId, byte[] Frame);

/// <summary>Packet Monitor가 패킷을 보고하는 지점(어댑터, 필터 드라이버 등).</summary>
internal sealed record PktMonSource(uint Id, uint SecondaryId, uint ParentId, Guid? Guid, MacAddress? Mac);

internal interface IPktMonApi
{
    /// <summary>
    /// ARP만 받는 우리 수집 세션을 새로 켠다. 다른 프로그램의 수집과 필터는 건드리지 않는다. 실패는 IOException.
    /// 콜백은 다른 스레드에서 온다.
    /// </summary>
    IPktMonCapture Start(Action<PktMonPacket> packet, Action<string> broken);
}

/// <summary>Dispose하면 수집을 끈다.</summary>
internal interface IPktMonCapture : IDisposable
{
    IReadOnlyList<PktMonSource> Sources();
}

/// <summary>PACKETMONITOR_STREAM_DATA_DESCRIPTOR가 가리키는 자료의 해석.</summary>
internal static class PktMonEvent
{
    private const int MetadataRead = 18, TypeEthernet = 1;

    public static bool TryRead(ReadOnlySpan<byte> data, uint metadataOffset, uint packetOffset, uint packetLength,
        out PktMonPacket? packet)
    {
        packet = null;
        if ((long)metadataOffset + MetadataRead > data.Length || packetOffset > data.Length) return false;
        // PACKETMONITOR_STREAM_METADATA: PktGroupId(0), PacketType(14), ComponentId(16)
        var metadata = data[(int)metadataOffset..];
        if (BinaryPrimitives.ReadUInt16LittleEndian(metadata[14..]) != TypeEthernet) return false;
        var length = (int)Math.Min(packetLength, (uint)(data.Length - (int)packetOffset));
        packet = new PktMonPacket(BinaryPrimitives.ReadUInt64LittleEndian(metadata),
            BinaryPrimitives.ReadUInt16LittleEndian(metadata[16..]), data.Slice((int)packetOffset, length).ToArray());
        return true;
    }
}

/// <summary>PACKETMONITOR_DATA_SOURCE_LIST의 해석.</summary>
internal static class PktMonSources
{
    // PACKETMONITOR_DATA_SOURCE_SPECIFICATION: Kind, Name[64], Description[128] 뒤의 위치. Detail은 8바이트 정렬이다
    private const int Size = 424, IdAt = 388, PresentAt = 400, DetailAt = 408;
    private const int GuidPresent = 1, MacPresent = 8;

    /// <param name="address">버퍼가 놓였던 주소. 목록의 포인터를 위치로 바꾼다. 버퍼 밖을 가리키는 것은 버린다.</param>
    public static IReadOnlyList<PktMonSource> Parse(ReadOnlySpan<byte> buffer, ulong address)
    {
        var result = new List<PktMonSource>();
        if (buffer.Length < 8) return result;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        if (count > (buffer.Length - 8) / 8) return result;
        for (var i = 0; i < count; i++)
        {
            var at = unchecked(BinaryPrimitives.ReadUInt64LittleEndian(buffer[(8 + i * 8)..]) - address);
            if (buffer.Length < Size || at > (ulong)(buffer.Length - Size)) continue;
            var source = buffer.Slice((int)at, Size);
            var present = BinaryPrimitives.ReadUInt32LittleEndian(source[PresentAt..]);
            result.Add(new PktMonSource(
                BinaryPrimitives.ReadUInt32LittleEndian(source[IdAt..]),
                BinaryPrimitives.ReadUInt32LittleEndian(source[(IdAt + 4)..]),
                BinaryPrimitives.ReadUInt32LittleEndian(source[(IdAt + 8)..]),
                (present & GuidPresent) != 0 ? new Guid(source.Slice(DetailAt, 16)) : null,
                (present & MacPresent) != 0 ? MacAddress.FromBytes(source.Slice(DetailAt, 6)) : null));
        }
        return result;
    }

    /// <summary>어댑터에 해당하는 지점의 번호들. 그 아래에 달린 것(필터 드라이버 등)을 포함한다.</summary>
    public static HashSet<uint> ComponentsFor(IReadOnlyList<PktMonSource> sources, Guid adapter, MacAddress mac)
    {
        var picked = sources.Where(s => s.Guid == adapter || (s.Guid is null && s.Mac == mac)).ToHashSet();
        bool grew;
        do
        {
            var ids = picked.Select(s => s.Id).ToHashSet();
            grew = false;
            foreach (var source in sources)
                if (source.ParentId != 0 && ids.Contains(source.ParentId)) grew |= picked.Add(source);
        }
        while (grew);
        var result = picked.Select(s => s.Id).ToHashSet();
        result.UnionWith(picked.Select(s => s.SecondaryId).Where(id => id != 0));
        return result;
    }
}

/// <summary>
/// 수집 세션 하나를 어댑터들이 나눠 쓴다. 처음 듣는 어댑터가 켜고 마지막이 닫으면 끈다.
/// 선택하지 않은 어댑터의 패킷은 바로 버린다.
/// </summary>
internal sealed class PktMonHub(IPktMonApi api)
{
    private const int Queue = 256, Recent = 64;

    private sealed class Session
    {
        public IPktMonCapture? Capture;
        public readonly List<Listener> Listeners = [];
        public bool Broken;
    }

    private sealed class Listener(PktMonHub hub, Session session, HashSet<uint> components) : IArpListener
    {
        public readonly HashSet<uint> Components = components;
        public readonly Channel<byte[]> Frames = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(Queue) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        private readonly Queue<(ulong, byte[])> _recent = new();

        public void Offer(PktMonPacket packet)
        {
            if (packet.GroupId != 0)
            {
                foreach (var (group, frame) in _recent)
                    if (group == packet.GroupId && frame.AsSpan().SequenceEqual(packet.Frame)) return;
                _recent.Enqueue((packet.GroupId, packet.Frame));
                if (_recent.Count > Recent) _recent.Dequeue();
            }
            Frames.Writer.TryWrite(packet.Frame);
        }

        public IAsyncEnumerable<byte[]> ReceiveAsync(CancellationToken c) => Frames.Reader.ReadAllAsync(c);

        public ValueTask DisposeAsync()
        {
            hub.Remove(session, this);
            return ValueTask.CompletedTask;
        }
    }

    // _turn은 켜고 끄는 일을, _gate는 콜백과 함께 쓰는 목록을 지킨다. 끄는 동안 콜백을 기다리므로 둘을 나눈다
    private readonly Lock _turn = new();
    private readonly Lock _gate = new();
    private Session? _session; // _turn

    public IArpListener Listen(Guid adapter, MacAddress mac)
    {
        lock (_turn)
        {
            var session = _session;
            bool broken;
            lock (_gate) broken = session?.Broken == true;
            if (session is null || broken)
            {
                if (session is not null) session.Capture?.Dispose();
                _session = null;
                session = new Session();
                session.Capture = api.Start(packet => OnPacket(session, packet), reason => OnBroken(session, reason));
                _session = session;
            }
            try
            {
                var components = PktMonSources.ComponentsFor(session.Capture!.Sources(), adapter, mac);
                if (components.Count == 0) throw new IOException("The adapter was not found in Packet Monitor");
                var listener = new Listener(this, session, components);
                lock (_gate) session.Listeners.Add(listener);
                return listener;
            }
            catch
            {
                CloseIfUnused(session);
                throw;
            }
        }
    }

    private void Remove(Session session, Listener listener)
    {
        lock (_turn)
        {
            bool removed;
            lock (_gate) removed = session.Listeners.Remove(listener);
            listener.Frames.Writer.TryComplete();
            if (removed) CloseIfUnused(session);
        }
    }

    // _turn 안에서 부른다
    private void CloseIfUnused(Session session)
    {
        lock (_gate)
            if (session.Listeners.Count > 0) return;
        // 끊겨서 이미 새 것으로 바꾼 세션은 그때 껐다
        if (_session != session) return;
        _session = null;
        session.Capture?.Dispose();
    }

    private void OnPacket(Session session, PktMonPacket packet)
    {
        lock (_gate)
            foreach (var listener in session.Listeners)
                if (listener.Components.Contains(packet.ComponentId)) listener.Offer(packet);
    }

    private void OnBroken(Session session, string reason)
    {
        lock (_gate)
        {
            session.Broken = true;
            foreach (var listener in session.Listeners) listener.Frames.Writer.TryComplete(new IOException(reason));
        }
    }
}
