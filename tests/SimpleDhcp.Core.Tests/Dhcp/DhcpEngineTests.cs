using System.Net;
using Microsoft.Extensions.Time.Testing;
using SimpleDhcp.Core.Dhcp;
using static SimpleDhcp.Core.Dhcp.DhcpMessageType;
using static SimpleDhcp.Core.Tests.Dhcp.DhcpTestData;

namespace SimpleDhcp.Core.Tests.Dhcp;

public class DhcpEngineTests
{
    private const string Server = "192.0.2.1";
    private static readonly IPEndPoint Broadcast = new(IPAddress.Broadcast, 68);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly Dictionary<IPAddress, MacAddress> _inUse = [];
    private readonly List<IPAddress> _probed = [];

    private DhcpEngine Engine(DhcpServerConfig? config = null, params Lease[] known)
        => new(config ?? Config(), known, (ip, _) =>
        {
            _probed.Add(ip);
            return Task.FromResult<MacAddress?>(_inUse.TryGetValue(ip, out var m) ? m : null);
        }, _time);

    private static Task<DhcpOutcome> Send(DhcpEngine e, DhcpMessage m) => e.HandleAsync(m, CancellationToken.None);

    private static async Task<IPAddress> Offer(DhcpEngine e, int mac, string? requested = null)
    {
        var o = await Send(e, Message(Discover, Mac(mac), requested));
        Assert.Equal(DhcpMessageType.Offer, o.Reply?.Type);
        return o.Reply!.YiAddr;
    }

    private static Task<DhcpOutcome> Select(DhcpEngine e, int mac, IPAddress address, string? hostName = null)
        => Send(e, Message(Request, Mac(mac), address.ToString(), Server, hostName: hostName));

    private static Task<DhcpOutcome> Reboot(DhcpEngine e, int mac, string address)
        => Send(e, Message(Request, Mac(mac), address));

    private static async Task<IPAddress> Grant(DhcpEngine e, int mac)
    {
        var ip = await Offer(e, mac);
        Assert.Equal(Ack, (await Select(e, mac, ip)).Reply?.Type);
        return ip;
    }

    private Lease Known(int mac, string address, int expiresInMinutes)
        => new(Mac(mac), Ip(address), null, _time.GetUtcNow().AddHours(-2), _time.GetUtcNow().AddMinutes(expiresInMinutes));

    private static void AssertNothing(DhcpOutcome o)
    {
        Assert.Null(o.Reply);
        Assert.Null(o.Destination);
        Assert.Null(o.Event);
    }

    private static void AssertNak(DhcpOutcome o)
    {
        Assert.Equal(Nak, o.Reply?.Type);
        Assert.Equal(Broadcast, o.Destination);
        Assert.Equal(IPAddress.Any, o.Reply!.YiAddr);
        Assert.Equal(new byte[] { 53, 54 }, o.Reply.Options.Keys.Order());
        Assert.Null(o.Event);
    }

    // ---- DISCOVER ----

    [Fact]
    public async Task 첫_빈_IP를_제안한다()
    {
        var o = await Send(Engine(), Message(Discover, Mac(1)));
        Assert.Equal(DhcpMessageType.Offer, o.Reply!.Type);
        Assert.Equal(2, o.Reply.Op);
        Assert.Equal(0x12345678u, o.Reply.Xid);
        Assert.Equal(Mac(1), o.Reply.ClientMac);
        Assert.Equal(Ip("192.0.2.100"), o.Reply.YiAddr);
        Assert.Equal(Broadcast, o.Destination);
        Assert.Null(o.Event);
    }

    [Fact]
    public async Task 예약이_이전_IP와_요청_IP보다_먼저다()
    {
        var config = Config(reservations: new() { [Mac(1)] = Ip("192.0.2.5") });
        var e = Engine(config, Known(1, "192.0.2.103", -1));
        Assert.Equal(Ip("192.0.2.5"), await Offer(e, 1, "192.0.2.107"));
    }

    [Fact]
    public async Task 이전_IP가_요청_IP보다_먼저다()
        => Assert.Equal(Ip("192.0.2.103"), await Offer(Engine(null, Known(1, "192.0.2.103", -1)), 1, "192.0.2.107"));

    [Fact]
    public async Task 요청_IP가_첫_빈_IP보다_먼저다()
        => Assert.Equal(Ip("192.0.2.107"), await Offer(Engine(), 1, "192.0.2.107"));

    [Theory]
    [InlineData("192.0.2.5")]
    [InlineData("198.51.100.5")]
    public async Task 범위_밖_요청_IP는_무시한다(string requested)
        => Assert.Equal(Ip("192.0.2.100"), await Offer(Engine(), 1, requested));

    [Fact]
    public async Task 다시_DISCOVER하면_같은_주소를_probe_없이_제안한다()
    {
        var e = Engine();
        var first = await Offer(e, 1, "192.0.2.105");
        _probed.Clear();
        Assert.Equal(first, await Offer(e, 1));
        Assert.Empty(_probed);
    }

    [Fact]
    public async Task 임대만_있는_주소는_확인하고_제안한다()
    {
        var e = Engine(null, Known(1, "192.0.2.103", 30));
        Assert.Equal(Ip("192.0.2.103"), await Offer(e, 1));
        Assert.Equal([Ip("192.0.2.103")], _probed);
    }

    [Fact]
    public async Task 임대가_남은_주소를_다른_장비가_쓰면_다른_주소를_제안한다()
    {
        _inUse[Ip("192.0.2.103")] = Mac(50);
        Assert.Equal(Ip("192.0.2.100"), await Offer(Engine(null, Known(1, "192.0.2.103", 30)), 1));
    }

    [Fact]
    public async Task 다른_장비가_쓰는_주소는_건너뛴다()
    {
        _inUse[Ip("192.0.2.100")] = Mac(50);
        _inUse[Ip("192.0.2.101")] = Mac(51);
        Assert.Equal(Ip("192.0.2.102"), await Offer(Engine(), 1));
    }

    [Fact]
    public async Task 같은_장비가_쓰는_주소는_그대로_쓴다()
    {
        _inUse[Ip("192.0.2.100")] = Mac(1);
        Assert.Equal(Ip("192.0.2.100"), await Offer(Engine(), 1));
    }

    [Fact]
    public async Task 예약_IP를_다른_장비가_쓰면_다음_순서로_넘어간다()
    {
        _inUse[Ip("192.0.2.5")] = Mac(50);
        var e = Engine(Config(reservations: new() { [Mac(1)] = Ip("192.0.2.5") }));
        var ip = await Offer(e, 1);
        Assert.Equal(Ip("192.0.2.100"), ip);
        Assert.Equal(Ack, (await Select(e, 1, ip)).Reply?.Type);
        // 예약 주소를 쓸 수 없는 동안에는 갱신을 거절하지 않는다
        var renew = await Send(e, Message(Request, Mac(1), ciaddr: ip.ToString()));
        Assert.Equal(Ack, renew.Reply?.Type);
    }

    [Fact]
    public async Task 예약된_IP는_다른_MAC에_주지_않는다()
    {
        var e = Engine(Config(reservations: new() { [Mac(9)] = Ip("192.0.2.100") }));
        Assert.Equal(Ip("192.0.2.101"), await Offer(e, 1, "192.0.2.100"));
        AssertNak(await Reboot(e, 2, "192.0.2.100"));
    }

    [Fact]
    public async Task SetReservations가_바로_반영되고_다른_주소를_쓰던_장비는_NAK로_옮긴다()
    {
        var e = Engine();
        var old = await Grant(e, 1);
        e.SetReservations(new Dictionary<MacAddress, IPAddress> { [Mac(1)] = Ip("192.0.2.5") });
        AssertNak(await Send(e, Message(Request, Mac(1), ciaddr: old.ToString())));
        Assert.Equal(Ip("192.0.2.5"), await Offer(e, 1));
    }

    [Fact]
    public async Task 제안한_주소는_60초_동안_다른_장비에_주지_않는다()
    {
        var e = Engine();
        await Offer(e, 1);
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(Ip("192.0.2.101"), await Offer(e, 2));
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(Ip("192.0.2.100"), await Offer(e, 3));
    }

    [Fact]
    public async Task 범위가_다_차면_응답하지_않고_PoolExhausted()
    {
        var e = Engine(Config(last: "192.0.2.101"));
        await Grant(e, 1);
        await Offer(e, 2);
        var o = await Send(e, Message(Discover, Mac(3)));
        Assert.Null(o.Reply);
        Assert.Equal(LeaseEventKind.PoolExhausted, o.Event?.Kind);
    }

    [Fact]
    public async Task 빈_주소가_없으면_가장_오래_만료된_주소를_재사용한다()
    {
        var e = Engine(Config(last: "192.0.2.101"), Known(1, "192.0.2.100", -10), Known(2, "192.0.2.101", -60));
        var ip = await Offer(e, 3);
        Assert.Equal(Ip("192.0.2.101"), ip);
        await Select(e, 3, ip);
        Assert.Equal([Mac(1), Mac(3)], e.Leases.Select(l => l.Mac).OrderBy(m => m.Value));
    }

    [Fact]
    public async Task 만료된_임대보다_빈_주소를_먼저_쓴다()
        => Assert.Equal(Ip("192.0.2.101"), await Offer(Engine(null, Known(1, "192.0.2.100", -10)), 2));

    [Fact]
    public async Task probe가_예외를_내면_응답_없음으로_본다()
    {
        var e = new DhcpEngine(Config(), [], (_, _) => throw new InvalidOperationException(), _time);
        Assert.Equal(Ip("192.0.2.100"), await Offer(e, 1));
    }

    [Fact]
    public async Task probe가_500ms를_넘기면_끊고_응답_없음으로_본다()
    {
        CancellationToken seen = default;
        var never = new TaskCompletionSource<MacAddress?>();
        var e = new DhcpEngine(Config(), [], (_, c) => { seen = c; return never.Task; }, _time);
        var task = Send(e, Message(Discover, Mac(1)));
        _time.Advance(TimeSpan.FromMilliseconds(499));
        Assert.False(task.IsCompleted);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        var o = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Ip("192.0.2.100"), o.Reply?.YiAddr);
        Assert.True(seen.IsCancellationRequested);
    }

    [Fact]
    public async Task 호출자의_취소는_전파한다()
    {
        var never = new TaskCompletionSource<MacAddress?>();
        var e = new DhcpEngine(Config(), [], (_, _) => never.Task, _time);
        using var cts = new CancellationTokenSource();
        var task = e.HandleAsync(Message(Discover, Mac(1)), cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task probe를_기다리는_동안_잠금을_쥐지_않고_바뀐_예약을_반영한다()
    {
        var pending = new TaskCompletionSource<MacAddress?>();
        var first = true;
        var e = new DhcpEngine(Config(), [], (_, _) =>
        {
            if (!first) return Task.FromResult<MacAddress?>(null);
            first = false;
            return pending.Task;
        }, _time);
        var task = Send(e, Message(Discover, Mac(1)));
        await Task.Run(() =>
        {
            _ = e.Leases;
            e.SetReservations(new Dictionary<MacAddress, IPAddress> { [Mac(2)] = Ip("192.0.2.100") });
        }).WaitAsync(TimeSpan.FromSeconds(5));
        pending.SetResult(null);
        Assert.Equal(Ip("192.0.2.101"), (await task).Reply?.YiAddr);
    }

    // ---- REQUEST ----

    [Fact]
    public async Task 우리_server_id면_ACK하고_Granted()
    {
        var e = Engine();
        var ip = await Offer(e, 1);
        var o = await Select(e, 1, ip, "device-a");
        Assert.Equal(Ack, o.Reply?.Type);
        Assert.Equal(ip, o.Reply!.YiAddr);
        Assert.Equal(Broadcast, o.Destination);
        Assert.Equal(LeaseEventKind.Granted, o.Event?.Kind);
        var lease = new Lease(Mac(1), ip, "device-a", _time.GetUtcNow(), _time.GetUtcNow().AddHours(1));
        Assert.Equal(lease, o.Event!.Lease);
        Assert.Equal([lease], e.Leases);
    }

    [Fact]
    public async Task 다른_장비의_주소를_고르면_NAK()
    {
        var e = Engine();
        var ip = await Grant(e, 1);
        AssertNak(await Select(e, 2, ip));
    }

    [Fact]
    public async Task 다른_server_id면_제안을_풀고_OtherServerSeen()
    {
        var e = Engine();
        var ip = await Offer(e, 1);
        var o = await Send(e, Message(Request, Mac(1), "198.51.100.5", "198.51.100.1"));
        Assert.Null(o.Reply);
        Assert.Equal(LeaseEventKind.OtherServerSeen, o.Event?.Kind);
        Assert.Equal(Ip("198.51.100.1"), o.Event!.OtherServer);
        Assert.Equal(ip, await Offer(e, 2));
    }

    [Theory]
    [InlineData("192.0.2.105")]
    [InlineData("192.0.2.110")]
    public async Task 재부팅_확인은_줄_수_있고_쓰는_장비가_없으면_ACK(string address)
    {
        var o = await Reboot(Engine(), 1, address);
        Assert.Equal([Ip(address)], _probed);
        Assert.Equal(Ack, o.Reply?.Type);
        Assert.Equal(Ip(address), o.Reply!.YiAddr);
        Assert.Equal(LeaseEventKind.Granted, o.Event?.Kind);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(-480)]
    public async Task 재부팅_확인에서_다른_장비가_쓰는_주소면_NAK하고_임대를_지운다(int expiresInMinutes)
    {
        _inUse[Ip("192.0.2.100")] = Mac(50);
        var e = Engine(null, Known(1, "192.0.2.100", expiresInMinutes));
        AssertNak(await Reboot(e, 1, "192.0.2.100"));
        Assert.Empty(e.Leases);
        Assert.Equal(Ip("192.0.2.101"), await Offer(e, 1, "192.0.2.100"));
    }

    [Fact]
    public async Task 재부팅_확인에서_같은_장비가_답하면_ACK()
    {
        _inUse[Ip("192.0.2.100")] = Mac(1);
        Assert.Equal(Ack, (await Reboot(Engine(), 1, "192.0.2.100")).Reply?.Type);
    }

    [Fact]
    public async Task 제안이_만료된_뒤의_REQUEST는_확인한다()
    {
        var e = Engine();
        var ip = await Offer(e, 1);
        _time.Advance(TimeSpan.FromSeconds(61));
        _inUse[ip] = Mac(50);
        AssertNak(await Select(e, 1, ip));
    }

    [Fact]
    public async Task 유효한_제안의_REQUEST와_갱신은_확인하지_않는다()
    {
        var e = Engine();
        var ip = await Offer(e, 1);
        _probed.Clear();
        _inUse[ip] = Mac(50);
        Assert.Equal(Ack, (await Select(e, 1, ip)).Reply?.Type);
        Assert.Equal(Ack, (await Send(e, Message(Request, Mac(1), ciaddr: ip.ToString()))).Reply?.Type);
        Assert.Empty(_probed);
    }

    [Fact]
    public async Task 예약_주소를_다른_장비가_쓰면_NAK는_한_번이다()
    {
        _inUse[Ip("192.0.2.5")] = Mac(50);
        var e = Engine(Config(reservations: new() { [Mac(1)] = Ip("192.0.2.5") }));
        AssertNak(await Reboot(e, 1, "192.0.2.5"));
        // 다른 주소를 계속 쓸 수 있어야 한다
        Assert.Equal(Ack, (await Reboot(e, 1, "192.0.2.100")).Reply?.Type);
    }

    [Fact]
    public async Task REQUEST를_확인하는_동안_잠금을_쥐지_않고_조건을_다시_본다()
    {
        var pending = new TaskCompletionSource<MacAddress?>();
        var e = new DhcpEngine(Config(), [], (_, _) => pending.Task, _time);
        var task = Reboot(e, 1, "192.0.2.100");
        await Task.Run(() => e.SetReservations(new Dictionary<MacAddress, IPAddress> { [Mac(2)] = Ip("192.0.2.100") }))
            .WaitAsync(TimeSpan.FromSeconds(5));
        pending.SetResult(null);
        AssertNak(await task);
    }

    [Theory]
    [InlineData("198.51.100.5")]
    [InlineData("192.0.2.5")]
    [InlineData("192.0.2.1")]
    public async Task 재부팅_확인은_줄_수_없는_주소면_NAK(string address) => AssertNak(await Reboot(Engine(), 1, address));

    [Fact]
    public async Task 재부팅_확인에서_다른_장비의_제안이나_임대면_NAK()
    {
        var e = Engine();
        var offered = await Offer(e, 1);
        AssertNak(await Reboot(e, 2, offered.ToString()));
        await Select(e, 1, offered);
        _time.Advance(TimeSpan.FromMinutes(59));
        AssertNak(await Reboot(e, 2, offered.ToString()));
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(Ack, (await Reboot(e, 2, offered.ToString())).Reply?.Type);
        Assert.Equal(Mac(2), Assert.Single(e.Leases).Mac);
    }

    [Fact]
    public async Task 같은_IP를_가진_장비가_재부팅해_다시_받으면_Granted()
    {
        var e = Engine();
        var ip = await Grant(e, 1);
        _time.Advance(TimeSpan.FromMinutes(1));
        var o = await Reboot(e, 1, ip.ToString());
        Assert.Equal(LeaseEventKind.Granted, o.Event?.Kind);
        Assert.Equal(_time.GetUtcNow(), o.Event!.Lease!.GrantedAt);
    }

    [Fact]
    public async Task 갱신은_ciaddr로_판단하고_Renewed()
    {
        var e = Engine();
        var ip = await Offer(e, 1);
        await Select(e, 1, ip, "device-a");
        var granted = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromMinutes(30));

        var o = await Send(e, Message(Request, Mac(1), ciaddr: ip.ToString()));

        Assert.Equal(Ack, o.Reply?.Type);
        Assert.Equal(ip, o.Reply!.YiAddr);
        Assert.Equal(ip, o.Reply.CiAddr);
        Assert.Equal(new IPEndPoint(ip, 68), o.Destination);
        Assert.Equal(LeaseEventKind.Renewed, o.Event?.Kind);
        Assert.Equal(new Lease(Mac(1), ip, "device-a", granted, _time.GetUtcNow().AddHours(1)), o.Event!.Lease);
    }

    [Fact]
    public async Task 갱신할_수_없는_주소는_브로드캐스트_NAK()
        => AssertNak(await Send(Engine(), Message(Request, Mac(1), ciaddr: "198.51.100.5")));

    [Fact]
    public async Task 주소를_알_수_없는_REQUEST는_무시한다() => AssertNothing(await Send(Engine(), Message(Request, Mac(1))));

    // ---- DECLINE, RELEASE, INFORM ----

    [Fact]
    public async Task DECLINE한_주소는_10분_동안_제외한다()
    {
        var e = Engine();
        var ip = await Grant(e, 1);
        var o = await Send(e, Message(Decline, Mac(1), ip.ToString(), Server));
        Assert.Null(o.Reply);
        Assert.Equal(LeaseEventKind.Declined, o.Event?.Kind);
        Assert.Equal(ip, o.Event!.Lease!.Address);
        Assert.Empty(e.Leases);
        _time.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(Ip("192.0.2.101"), await Offer(e, 1, ip.ToString()));
        AssertNak(await Reboot(e, 2, ip.ToString()));
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(ip, await Offer(e, 3));
    }

    [Fact]
    public async Task 남의_주소에_대한_DECLINE은_무시한다()
    {
        var e = Engine();
        var ip = await Grant(e, 1);
        AssertNothing(await Send(e, Message(Decline, Mac(2), ip.ToString(), Server)));
        Assert.Single(e.Leases);
    }

    [Fact]
    public async Task 가진_적_없는_주소의_DECLINE은_무시한다()
    {
        var e = Engine();
        for (var i = 100; i <= 110; i++)
            AssertNothing(await Send(e, Message(Decline, Mac(7), $"192.0.2.{i}", Server)));
        Assert.Equal(Ip("192.0.2.100"), await Offer(e, 1));
    }

    [Fact]
    public async Task 제안이_만료되어_지워진_뒤의_DECLINE도_받는다()
    {
        var e = Engine();
        var ip = await Offer(e, 1);
        _time.Advance(TimeSpan.FromSeconds(61));
        await Offer(e, 2, "192.0.2.109");
        var o = await Send(e, Message(Decline, Mac(1), ip.ToString(), Server));
        Assert.Equal(LeaseEventKind.Declined, o.Event?.Kind);
    }

    [Fact]
    public async Task 만료된_제안과_거절_기록은_지운다()
    {
        var e = Engine();
        await Send(e, Message(Decline, Mac(1), (await Grant(e, 1)).ToString(), Server));
        for (var round = 0; round < 20; round++)
        {
            for (var i = 0; i < 5; i++) await Offer(e, 1000 + round * 10 + i);
            _time.Advance(TimeSpan.FromSeconds(61));
        }
        await Offer(e, 2);
        Assert.Equal(1, Count(e, "_offers"));
        Assert.Equal(0, Count(e, "_declined"));
    }

    private static int Count(DhcpEngine e, string field)
        => ((System.Collections.ICollection)typeof(DhcpEngine)
            .GetField(field, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(e)!).Count;

    [Fact]
    public async Task 만료_시각이_임대_시간보다_먼_기록은_줄인다()
    {
        var known = Enumerable.Range(0, 11).Select(i => Known(500 + i, $"192.0.2.{100 + i}", 60 * 24 * 365)).ToArray();
        var e = Engine(null, known);
        Assert.All(e.Leases, l => Assert.Equal(_time.GetUtcNow().AddHours(1), l.ExpiresAt));
        _time.Advance(TimeSpan.FromMinutes(61));
        await Offer(e, 1);
    }

    [Fact]
    public async Task RELEASE는_만료시키고_기억은_남긴다()
    {
        var e = Engine();
        await Grant(e, 1);
        var ip = await Grant(e, 2);
        _time.Advance(TimeSpan.FromMinutes(1));

        var o = await Send(e, Message(Release, Mac(2), serverId: Server, ciaddr: ip.ToString()));

        Assert.Null(o.Reply);
        Assert.Equal(LeaseEventKind.Released, o.Event?.Kind);
        Assert.Equal(_time.GetUtcNow(), o.Event!.Lease!.ExpiresAt);
        Assert.Equal(2, e.Leases.Count);
        Assert.Equal(ip, await Offer(e, 2));
    }

    [Fact]
    public async Task 맞지_않는_RELEASE는_무시한다()
    {
        var e = Engine();
        var ip = await Grant(e, 1);
        AssertNothing(await Send(e, Message(Release, Mac(2), ciaddr: ip.ToString())));
        AssertNothing(await Send(e, Message(Release, Mac(1), serverId: "198.51.100.1", ciaddr: ip.ToString())));
        Assert.True(Assert.Single(e.Leases).ExpiresAt > _time.GetUtcNow());
    }

    [Fact]
    public async Task INFORM은_주소와_임대_시간_없이_ACK()
    {
        var o = await Send(Engine(), Message(Inform, Mac(1), ciaddr: "192.0.2.50"));
        Assert.Equal(Ack, o.Reply?.Type);
        Assert.Equal(IPAddress.Any, o.Reply!.YiAddr);
        Assert.Equal(new byte[] { 1, 53, 54 }, o.Reply.Options.Keys.Order());
        Assert.Equal(new IPEndPoint(Ip("192.0.2.50"), 68), o.Destination);
        Assert.Null(o.Event);
    }

    // ---- 공통 ----

    [Fact]
    public async Task 릴레이_요청과_응답_메시지는_무시한다()
    {
        var e = Engine();
        var relayed = Message(Discover, Mac(1));
        relayed.GiAddr = Ip("192.0.2.9");
        AssertNothing(await Send(e, relayed));
        var reply = Message(Discover, Mac(1));
        reply.Op = 2;
        AssertNothing(await Send(e, reply));
    }

    [Fact]
    public async Task 종류가_없거나_장비_MAC이_아니면_무시한다()
    {
        var e = Engine();
        var bootp = Message(Discover, Mac(1));
        bootp.Type = null;
        AssertNothing(await Send(e, bootp));
        AssertNothing(await Send(e, Message(Discover, default)));
        AssertNothing(await Send(e, Message(DhcpMessageType.Offer, Mac(1))));
    }

    [Fact]
    public async Task 응답_옵션()
    {
        var e = Engine();
        var offer = await Send(e, Message(Discover, Mac(1)));
        var ack = await Select(e, 1, offer.Reply!.YiAddr);
        foreach (var reply in new[] { offer.Reply, ack.Reply! })
        {
            Assert.Equal(new byte[] { 1, 51, 53, 54, 58, 59 }, reply.Options.Keys.Order());
            Assert.Equal(Ip(Server).GetAddressBytes(), reply.Options[54]);
            Assert.Equal(new byte[] { 255, 255, 255, 0 }, reply.Options[1]);
            Assert.Equal(new byte[] { 0, 0, 0x0E, 0x10 }, reply.Options[51]);
            Assert.Equal(new byte[] { 0, 0, 0x07, 0x08 }, reply.Options[58]);
            Assert.Equal(new byte[] { 0, 0, 0x0C, 0x4E }, reply.Options[59]);
        }
    }

    [Fact]
    public async Task 게이트웨이와_DNS는_설정했을_때만()
    {
        var e = Engine(Config(gateway: true, dns: ["192.0.2.2", "192.0.2.3"]));
        var o = await Send(e, Message(Discover, Mac(1)));
        Assert.Equal(Ip(Server).GetAddressBytes(), o.Reply!.Options[3]);
        Assert.Equal(new byte[] { 192, 0, 2, 2, 192, 0, 2, 3 }, o.Reply.Options[6]);
    }

    [Theory]
    [InlineData("dev\u0001ice\r\n\0", "device")]
    [InlineData("\0\0", null)]
    public async Task 호스트_이름의_제어_문자를_지운다(string raw, string? expected)
    {
        var e = Engine();
        var o = await Select(e, 1, await Offer(e, 1), raw);
        Assert.Equal(expected, o.Event!.Lease!.HostName);
    }

    [Fact]
    public async Task 호스트_이름은_63자로_자른다()
    {
        var e = Engine();
        var o = await Select(e, 1, await Offer(e, 1), new string('a', 100));
        Assert.Equal(new string('a', 63), o.Event!.Lease!.HostName);
    }

    [Fact]
    public void 대역에_맞지_않는_알려진_임대는_무시한다()
    {
        var e = Engine(null, Known(1, "192.0.2.103", -1), Known(2, "198.51.100.5", 30),
            Known(3, Server, 30), Known(4, "192.0.2.255", 30));
        Assert.Equal(Mac(1), Assert.Single(e.Leases).Mac);
    }

    [Fact]
    public void 잘못된_설정으로는_만들_수_없다()
        => Assert.Throws<ArgumentException>(() => Engine(Config("192.0.2.110", "192.0.2.100")));
}
