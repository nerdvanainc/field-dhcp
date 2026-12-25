using System.Text;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform.Tests;

public sealed class IpcProtocolTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private static LineChannel Reading(string text) => new(new MemoryStream(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public async Task 모든_메시지가_한_줄_JSON으로_오간다()
    {
        var lease = new LeaseDto("02:00:00:00:00:99", "192.168.100.100", "장비", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        IpcMessage[] messages =
        [
            IpcConvert.ToCommand(1, Rig.Request(unverified: true)),
            new StopCommand(2), new SetReservationsCommand(3, [new("02:00:00:00:00:99", "192.168.100.50")]), new RestoreCommand(4),
            new StateMessage("a", "Running"), new ReplyMessage(1, true), new LeaseMessage("a", "Granted", lease, null),
            new NoticeMessage("link-down", ["eth0"]), new ErrorMessage("other-server", ["192.168.100.9"]),
            new ActivityMessage("a", "Offer", "02:00:00:00:00:99"), new StopCommand(5, "a"),
            new TimeServedMessage("a", "192.168.100.100"),
            new TftpRequestMessage("a", "192.168.100.100", 40000, [0, 1, 97, 0]),
        ];
        var stream = new MemoryStream();
        var writer = new LineChannel(stream);
        foreach (var message in messages) await writer.WriteAsync(message, None);
        var text = Encoding.UTF8.GetString(stream.ToArray());
        Assert.Equal(messages.Length, text.Count(c => c == '\n'));
        Assert.StartsWith("{\"type\":\"start\"", text);

        var reader = Reading(text);
        foreach (var message in messages)
            Assert.Equal(message.GetType(), (await reader.ReadAsync(None))!.GetType());
        Assert.Null(await reader.ReadAsync(None));
    }

    [Fact]
    public async Task 고정_IP_찾기_메시지가_오간다()
    {
        IpcMessage[] messages =
        [
            new FindStaticCommand(1, "a", ["10.0.0.0/24"]), new CancelFindCommand(2, "a"),
            new ConnectStaticCommand(3, "a", "10.0.0.5", 24), new StaticDeviceMessage("a", "02:00:00:00:00:99", "10.0.0.5"),
            new FindProgressMessage("a", 1, 2, "10.0.0.0/24", false), new FindProgressMessage("a", 2, 2, null, true),
        ];
        var stream = new MemoryStream();
        var writer = new LineChannel(stream);
        foreach (var message in messages) await writer.WriteAsync(message, None);
        var reader = Reading(Encoding.UTF8.GetString(stream.ToArray()));
        foreach (var message in messages)
            Assert.Equal(message.GetType(), (await reader.ReadAsync(None))!.GetType());
    }

    [Fact]
    public void 고정_IP_찾기_값은_개수와_범위를_본다()
    {
        Assert.Equal(32, IpcConvert.Subnets([.. Enumerable.Repeat("10.0.0.0/24", 32)]).Length);
        Assert.Throws<IpcProtocolException>(() => IpcConvert.Subnets([.. Enumerable.Repeat("10.0.0.0/24", 33)]));
        Assert.Throws<IpcProtocolException>(() => IpcConvert.Subnets([null!]));
        Assert.Throws<IpcProtocolException>(() => IpcConvert.Subnets([new string('1', 19)]));
        Assert.Throws<IpcProtocolException>(() => IpcConvert.Prefix(33));
        Assert.Throws<IpcProtocolException>(() => IpcConvert.ToProgress(new("a", 2, 1, null, true)));
        Assert.Throws<IpcProtocolException>(() => IpcConvert.ToProgress(new("a", 0, 33, null, true)));
    }

    [Theory]
    [InlineData("""{"type":"findStatic","id":1,"adapterId":"a"}""")]
    [InlineData("""{"type":"findStatic","id":1,"adapterId":"a","subnets":null}""")]
    [InlineData("""{"type":"findStatic","id":1,"adapterId":"a","subnets":[],"source":"10.0.0.1"}""")]
    [InlineData("""{"type":"cancelFind","id":1}""")]
    [InlineData("""{"type":"connectStatic","id":1,"adapterId":"a","address":"10.0.0.5"}""")]
    [InlineData("""{"type":"staticDevice","adapterId":"a","address":"10.0.0.5"}""")]
    [InlineData("""{"type":"findProgress","adapterId":"a","index":1,"total":2,"finished":false}""")]
    public async Task 고정_IP_찾기_메시지의_모르거나_빠진_필드는_거부한다(string line)
        => await Assert.ThrowsAsync<IpcProtocolException>(() => Reading(line + "\n").ReadAsync(None));

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("hello")]
    [InlineData("{}")]
    [InlineData("""{"id":1}""")]
    [InlineData("""{"type":"findStatic","id":1}""")]
    [InlineData("""{"type":"stop","id":1,"force":true}""")]
    [InlineData("""{"type":"stop"}""")]
    [InlineData("""{"type":"stop","id":1,"id":2}""")]
    [InlineData("""{"type":"stop","id":"1"}""")]
    [InlineData("""{"type":"notice","code":null,"args":[]}""")]
    [InlineData("""{"type":"activity","adapterId":"a","kind":"Offer"}""")]
    [InlineData("""{"type":"activity","adapterId":"a","kind":"Offer","mac":null}""")]
    [InlineData("""{"type":"activity","kind":"Offer","mac":"02:00:00:00:00:99"}""")]
    [InlineData("""{"type":"state","state":"Running"}""")]
    [InlineData("""{"type":"timeServed","adapterId":"a"}""")]
    [InlineData("""{"type":"timeServed","adapterId":"a","address":"10.0.0.2","mac":"x"}""")]
    [InlineData("""{"type":"setReservations","id":1,"reservations":[{"mac":"02:00:00:00:00:99","address":"10.0.0.2","x":1}]}""")]
    public async Task 모르는_종류와_필드와_잘못된_형식은_거부한다(string line)
        => await Assert.ThrowsAsync<IpcProtocolException>(() => Reading(line + "\n").ReadAsync(None));

    /// <summary>줄바꿈 없이 끝없이 보내는 상대.</summary>
    private sealed class Endless : MemoryStream
    {
        public long Given;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default)
        {
            var n = Math.Min(buffer.Length, 1000);
            buffer.Span[..n].Fill((byte)'a');
            Given += n;
            return new(n);
        }
    }

    [Fact]
    public async Task 너무_긴_메시지는_읽는_도중에_끊는다()
    {
        var stream = new Endless();
        await Assert.ThrowsAsync<IpcProtocolException>(() => new LineChannel(stream).ReadAsync(None));
        Assert.InRange(stream.Given, 1, LineChannel.MaxMessage);
    }

    [Fact]
    public async Task 상한까지는_받고_넘는_것은_보내지_않는다()
    {
        var head = """{"type":"stop","id":1}""";
        var exact = head + new string(' ', LineChannel.MaxMessage - head.Length - 1) + "\n";
        Assert.IsType<StopCommand>(await Reading(exact).ReadAsync(None));
        await Assert.ThrowsAsync<IpcProtocolException>(() => Reading(" " + exact).ReadAsync(None));

        var stream = new MemoryStream();
        await Assert.ThrowsAsync<IpcProtocolException>(
            () => new LineChannel(stream).WriteAsync(new NoticeMessage("x", [new string('a', 70_000)]), None));
        Assert.Equal(0, stream.Length);
    }

    [Fact]
    public async Task 줄이_끝나기_전에_끊기면_끝으로_본다() => Assert.Null(await Reading("""{"type":"stop",""").ReadAsync(None));

    [Fact]
    public void 시작_요청은_그대로_복원된다()
    {
        var request = Rig.Request(connected: true) with
        {
            KnownLeases = [new Lease(Rig.Device, Sample.Server, "host", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)],
        };
        request = request with
        {
            Config = request.Config with
            {
                SendGateway = true,
                DnsServers = [IPAddress.Parse("10.0.0.53")],
                Reservations = new Dictionary<MacAddress, IPAddress> { [Rig.Device] = IPAddress.Parse("192.168.100.50") },
            },
        };
        var back = IpcConvert.ToRequest(IpcConvert.ToCommand(1, request));
        Assert.Equal((request.AdapterId, false, true), (back.AdapterId, back.AllowUnverified, back.AllowConnectedNetwork));
        Assert.Equal(request.Config.ServerAddress, back.Config.ServerAddress);
        Assert.Equal((request.Config.PoolFirst, request.Config.PoolLast, request.Config.LeaseTime, true),
            (back.Config.PoolFirst, back.Config.PoolLast, back.Config.LeaseTime, back.Config.SendGateway));
        Assert.Equal(request.Config.DnsServers, back.Config.DnsServers);
        Assert.Equal(request.Config.Reservations, back.Config.Reservations);
        Assert.Equal(request.KnownLeases, back.KnownLeases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 시간_서버_설정을_전달한다(bool on)
    {
        var request = Rig.Request();
        request = request with { Config = request.Config with { TimeServer = on } };
        var line = LineChannel.Serialize(IpcConvert.ToCommand(1, request));
        var command = (StartCommand)System.Text.Json.JsonSerializer.Deserialize(line, IpcContext.Default.IpcMessage)!;
        Assert.Equal(on, IpcConvert.ToRequest(command).Config.TimeServer);
    }

    [Fact]
    public void 권한_쪽은_받은_값을_다시_검증한다()
    {
        var good = IpcConvert.ToCommand(1, Rig.Request());
        var lease = new LeaseDto("02:00:00:00:00:99", "192.168.100.100", null, default, default);
        var reservation = new ReservationDto("02:00:00:00:00:99", "192.168.100.50");
        StartCommand[] bad =
        [
            good with { AdapterId = "" }, good with { AdapterId = new string('a', 300) },
            good with { ServerAddress = "192.168.1" }, good with { PoolFirst = "::1" }, good with { LeaseSeconds = -1 },
            good with { PrefixLength = 40 },
            good with { Dns = [null!] }, good with { Dns = Enumerable.Repeat("10.0.0.1", 20).ToArray() },
            good with { Reservations = [null!] }, good with { Reservations = [reservation, reservation] },
            good with { Reservations = [reservation with { Mac = "zz" }] },
            good with { Reservations = Enumerable.Repeat(reservation, 300).ToArray() },
            good with { Leases = [lease with { HostName = new string('a', 64) }] },
            good with { Leases = [lease with { HostName = "a\u0007" }] },
            good with { Leases = [lease with { Address = "x" }] },
            good with { Leases = Enumerable.Repeat(lease, 300).ToArray() },
        ];
        Assert.All(bad, b => Assert.Throws<IpcProtocolException>(() => IpcConvert.ToRequest(b)));
    }

    [Fact]
    public async Task 임대가_많으면_최근_것만_한_메시지에_담는다()
    {
        var leases = Enumerable.Range(1, 1000).Select(i => new Lease(new MacAddress(0x020000000000UL + (ulong)i),
            IPAddress.Parse("192.168.100.100"), new string('가', 100), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(i))).ToArray();
        var command = IpcConvert.ToCommand(1, Rig.Request() with { KnownLeases = leases });
        var stream = new MemoryStream();
        await new LineChannel(stream).WriteAsync(command, None);
        Assert.InRange(command.Leases.Length, 50, IpcConvert.MaxLeases);
        Assert.Equal(leases[^1].Mac.ToString(), command.Leases[0].Mac);
        IpcConvert.ToRequest(command);
    }
}
