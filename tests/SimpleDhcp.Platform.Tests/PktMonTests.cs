using System.Buffers.Binary;

namespace SimpleDhcp.Platform.Tests;

/// <summary>PktMon의 이벤트 해석과 여러 어댑터의 공유. 시스템의 수집은 켜지 않는다.</summary>
public sealed class PktMonTests
{
    private static readonly Guid GuidA = new("11111111-2222-3333-4444-555555555555"), GuidB = new("22222222-2222-3333-4444-555555555555");
    private static readonly MacAddress MacA = new(0x020000000001), MacB = new(0x020000000002);

    /// <summary>메타데이터(48바이트) 뒤에 패킷이 오는 스트림 자료.</summary>
    private static byte[] Data(ulong group, ushort type, ushort component, byte[] packet)
    {
        var data = new byte[48 + packet.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(data, group);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), type);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(16), component);
        packet.CopyTo(data, 48);
        return data;
    }

    [Fact]
    public void 이더넷_패킷의_구성요소와_내용을_읽는다()
    {
        Assert.True(PktMonEvent.TryRead(Data(7, 1, 12, [1, 2, 3]), 0, 48, 3, out var packet));
        Assert.Equal((7UL, 12U), (packet!.GroupId, packet.ComponentId));
        Assert.Equal([1, 2, 3], packet.Frame);
        // 잘려 온 패킷은 받은 만큼만
        Assert.True(PktMonEvent.TryRead(Data(7, 1, 12, [1, 2, 3]), 0, 48, 1500, out packet));
        Assert.Equal(3, packet!.Frame.Length);
    }

    [Theory]
    [InlineData(2, 0u, 48u)] // Wi-Fi 프레임
    [InlineData(0, 0u, 48u)]
    [InlineData(1, 40u, 48u)] // 메타데이터가 밖으로 나감
    [InlineData(1, uint.MaxValue, 48u)]
    [InlineData(1, 0u, 52u)] // 패킷이 밖에서 시작
    [InlineData(1, 0u, uint.MaxValue)]
    public void 이더넷이_아니거나_범위를_벗어나면_버린다(int type, uint metadata, uint offset)
        => Assert.False(PktMonEvent.TryRead(Data(7, (ushort)type, 12, [1, 2, 3]), metadata, offset, 3, out _));

    private static byte[] SourceList(params (uint Id, uint Secondary, uint Parent, Guid? Guid, MacAddress? Mac)[] sources)
    {
        const ulong Base = 0x10000;
        const int Size = 424;
        var first = 8 + sources.Length * 8;
        var buffer = new byte[first + sources.Length * Size];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, (uint)sources.Length);
        for (var i = 0; i < sources.Length; i++)
        {
            var at = first + i * Size;
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(8 + i * 8), Base + (ulong)at);
            var s = buffer.AsSpan(at, Size);
            BinaryPrimitives.WriteUInt32LittleEndian(s[388..], sources[i].Id);
            BinaryPrimitives.WriteUInt32LittleEndian(s[392..], sources[i].Secondary);
            BinaryPrimitives.WriteUInt32LittleEndian(s[396..], sources[i].Parent);
            if (sources[i].Guid is { } guid)
            {
                s[400] = 1;
                guid.TryWriteBytes(s[408..]);
            }
            else if (sources[i].Mac is { } mac)
            {
                s[400] = 8;
                for (var b = 0; b < 6; b++) s[408 + b] = (byte)(mac.Value >> (40 - 8 * b));
            }
        }
        return buffer;
    }

    [Fact]
    public void 구성요소_목록을_읽고_버퍼_밖의_포인터는_버린다()
    {
        var buffer = SourceList((3, 4, 0, GuidA, null), (9, 0, 3, null, MacA));
        var sources = PktMonSources.Parse(buffer, 0x10000);
        Assert.Equal([new(3, 4, 0, GuidA, null), new PktMonSource(9, 0, 3, null, MacA)], sources);

        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(8), 0x10000UL + (ulong)buffer.Length - 10);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(16), 5);
        Assert.Empty(PktMonSources.Parse(buffer, 0x10000));
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, uint.MaxValue);
        Assert.Empty(PktMonSources.Parse(buffer, 0x10000));
        Assert.Empty(PktMonSources.Parse([1, 2], 0x10000));
    }

    [Fact]
    public void 어댑터의_구성요소는_GUID나_MAC이_같은_것과_그_아래의_것이다()
    {
        PktMonSource[] sources =
        [
            new(1, 101, 0, GuidA, null), new(2, 0, 1, null, null), new(3, 0, 2, null, null), new(4, 0, 0, null, MacA),
            new(5, 0, 0, GuidB, null), new(6, 0, 5, null, null), new(7, 0, 0, null, MacB),
        ];
        Assert.Equal(new uint[] { 1, 2, 3, 4, 101 }, PktMonSources.ComponentsFor(sources, GuidA, MacA).Order());
        Assert.Equal(new uint[] { 5, 6, 7 }, PktMonSources.ComponentsFor(sources, GuidB, MacB).Order());
        Assert.Empty(PktMonSources.ComponentsFor(sources, Guid.NewGuid(), new MacAddress(0x020000000003)));
    }

    private sealed class FakeApi : IPktMonApi
    {
        public int Started, Stopped;
        public Exception? Fail { get; set; }
        public Action<PktMonPacket> Packet = _ => { };
        public Action<string> Broken = _ => { };

        private sealed class Capture(FakeApi api) : IPktMonCapture
        {
            public IReadOnlyList<PktMonSource> Sources() => [new(1, 0, 0, GuidA, null), new(2, 0, 0, GuidB, null)];
            public void Dispose() => api.Stopped++;
        }

        public IPktMonCapture Start(Action<PktMonPacket> packet, Action<string> broken)
        {
            if (Fail is not null) throw Fail;
            Started++;
            (Packet, Broken) = (packet, broken);
            return new Capture(this);
        }
    }

    private static async Task<List<byte>> Read(IArpListener listener, int count)
    {
        var result = new List<byte>();
        if (count == 0) return result;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var frame in listener.ReceiveAsync(timeout.Token))
        {
            result.Add(frame[0]);
            if (result.Count == count) break;
        }
        return result;
    }

    [Fact]
    public async Task 어댑터들은_수집_하나를_나눠_쓰고_마지막이_닫으면_끈다()
    {
        var api = new FakeApi();
        var hub = new PktMonHub(api);
        var a = hub.Listen(GuidA, MacA);
        var b = hub.Listen(GuidB, MacB);
        Assert.Equal((1, 0), (api.Started, api.Stopped));

        api.Packet(new(5, 1, [10]));
        api.Packet(new(5, 1, [10])); // 필터와 랜 어댑터에서 한 번씩 보인다
        api.Packet(new(5, 1, [11]));
        api.Packet(new(6, 1, [10]));
        api.Packet(new(0, 1, [12]));
        api.Packet(new(0, 1, [12])); // 묶음 번호가 없으면 거르지 않는다
        api.Packet(new(7, 2, [20]));
        api.Packet(new(8, 99, [30])); // 다른 어댑터
        Assert.Equal([10, 11, 10, 12, 12], await Read(a, 5));
        Assert.Equal([20], await Read(b, 1));

        await a.DisposeAsync();
        Assert.Equal(0, api.Stopped);
        await b.DisposeAsync();
        await b.DisposeAsync();
        Assert.Equal(1, api.Stopped);

        await using var again = hub.Listen(GuidA, MacA);
        Assert.Equal(2, api.Started);
    }

    [Fact]
    public async Task 수집이_끊기면_모두_예외로_끝나고_다음은_새로_켠다()
    {
        var api = new FakeApi();
        var hub = new PktMonHub(api);
        var a = hub.Listen(GuidA, MacA);
        var b = hub.Listen(GuidB, MacB);
        api.Broken("fatal 13");
        await Assert.ThrowsAsync<IOException>(() => Read(a, 1));
        await Assert.ThrowsAsync<IOException>(() => Read(b, 1));
        var c = hub.Listen(GuidA, MacA);
        Assert.Equal((2, 1), (api.Started, api.Stopped));
        await a.DisposeAsync();
        await b.DisposeAsync();
        Assert.Equal(1, api.Stopped);
        await c.DisposeAsync();
        Assert.Equal(2, api.Stopped);
    }

    [Fact]
    public void 켜지_못하거나_어댑터를_찾지_못하면_예외이며_켠_것은_끈다()
    {
        var api = new FakeApi { Fail = new IOException("busy") };
        var hub = new PktMonHub(api);
        Assert.Throws<IOException>(() => hub.Listen(GuidA, MacA));
        api.Fail = null;
        Assert.Throws<IOException>(() => hub.Listen(Guid.NewGuid(), new MacAddress(0x020000000009)));
        Assert.Equal((1, 1), (api.Started, api.Stopped));
    }

    [Fact]
    public void 네이티브_구조체의_배치()
    {
        var filter = PktMonApi.ArpConstraint();
        Assert.True(filter.Length >= 216);
        Assert.Equal(8, BinaryPrimitives.ReadInt32LittleEndian(filter.AsSpan(128))); // IsPresent.EtherType
        Assert.Equal(0x0806, BinaryPrimitives.ReadUInt16LittleEndian(filter.AsSpan(146)));
    }

    [Fact]
    public void Linux_소켓_주소의_배치()
    {
        var address = LinuxPacketSocket.Address(5);
        Assert.Equal(20, address.Length);
        Assert.Equal(17, BitConverter.ToUInt16(address));
        Assert.Equal([0x08, 0x06], address[2..4]);
        Assert.Equal(5, BitConverter.ToInt32(address, 4));
    }
}
