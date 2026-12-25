using System.Net.Sockets;
using System.Threading.Channels;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform.Tests;

public class OtherServerTests
{
    private static readonly IPAddress Other = IPAddress.Parse("192.0.2.1");
    private const uint Xid = 0x11223344;

    private sealed class FakeSocket : IProbeSocket
    {
        public Channel<ProbeDatagram> Incoming { get; } = Channel.CreateUnbounded<ProbeDatagram>();
        public List<DhcpMessage> Sent { get; } = [];
        public Action<DhcpMessage, FakeSocket>? OnSend { get; set; }
        public SocketException? SendError { get; set; }

        public Task SendAsync(byte[] data, CancellationToken cancel)
        {
            if (SendError is not null) throw SendError;
            Assert.True(DhcpMessage.TryParse(data, out var message));
            Sent.Add(message!);
            OnSend?.Invoke(message!, this);
            return Task.CompletedTask;
        }

        public async Task<ProbeDatagram> ReceiveAsync(CancellationToken cancel) => await Incoming.Reader.ReadAsync(cancel);
        public void Dispose() { }
    }

    private static void Reply(FakeSocket socket, DhcpMessage request, uint xidOffset = 0, int index = 7,
        DhcpMessageType type = DhcpMessageType.Offer, bool serverId = true)
    {
        var reply = new DhcpMessage { Op = 2, Xid = request.Xid + xidOffset, ClientMac = request.ClientMac, Type = type };
        if (serverId) reply.Options[54] = Other.GetAddressBytes();
        socket.Incoming.Writer.TryWrite(new(reply.ToBytes(), IPAddress.Parse("192.0.2.2"), index));
    }

    private static Task<OtherServerResult> Find(FakeSocket socket, AdapterInfo? adapter = null)
        => new OtherServerDetector(_ => socket, TimeSpan.FromMilliseconds(200)).FindAsync(adapter ?? Sample.Adapter(), Xid, default);

    [Fact]
    public async Task OFFER가_오면_server_id를_돌려준다()
    {
        var socket = new FakeSocket { OnSend = (m, s) => Reply(s, m) };
        var result = await Find(socket);
        Assert.Equal((OtherServerStatus.Found, Other), (result.Status, result.Server));
        var sent = socket.Sent[0];
        Assert.Equal((DhcpMessageType.Discover, Sample.Mac, (byte)1, (ushort)0x8000), (sent.Type, sent.ClientMac, sent.Op, sent.Flags));
    }

    [Fact]
    public async Task server_id가_없으면_보낸_주소다()
    {
        var socket = new FakeSocket { OnSend = (m, s) => Reply(s, m, serverId: false) };
        Assert.Equal(IPAddress.Parse("192.0.2.2"), (await Find(socket)).Server);
    }

    [Fact]
    public async Task 다른_xid와_다른_어댑터와_다른_종류는_무시한다()
    {
        var socket = new FakeSocket
        {
            OnSend = (m, s) =>
            {
                Reply(s, m, xidOffset: 1);
                Reply(s, m, index: 3);
                Reply(s, m, type: DhcpMessageType.Ack);
                s.Incoming.Writer.TryWrite(new([1, 2, 3], Other, 7));
            },
        };
        Assert.Equal(OtherServerStatus.NotFound, (await Find(socket)).Status);
    }

    [Fact]
    public async Task 받은_xid로_보내고_다시_보낼_때도_같다()
    {
        var socket = new FakeSocket();
        await Find(socket);
        Assert.Equal([Xid, Xid], socket.Sent.Select(m => m.Xid));
    }

    [Fact]
    public async Task 열지_못하면_확인하지_못함이다()
    {
        var detector = new OtherServerDetector(_ => throw new SocketException((int)SocketError.AccessDenied), TimeSpan.FromMilliseconds(100));
        var result = await detector.FindAsync(Sample.Adapter(), Xid, default);
        Assert.Equal(OtherServerStatus.Unknown, result.Status);
        Assert.NotNull(result.Reason);
    }

    [Fact]
    public async Task 보내지_못하면_확인하지_못함이다()
    {
        var socket = new FakeSocket { SendError = new SocketException((int)SocketError.NetworkUnreachable) };
        Assert.Equal(OtherServerStatus.Unknown, (await Find(socket)).Status);
    }

    [Fact]
    public async Task 링크가_없으면_확인하지_못함이다()
    {
        var socket = new FakeSocket();
        Assert.Equal(OtherServerStatus.Unknown, (await Find(socket, Sample.Adapter(up: false))).Status);
        Assert.Empty(socket.Sent);
    }

    [Fact]
    public async Task 취소는_그대로_알린다()
    {
        using var cancel = new CancellationTokenSource(50);
        var detector = new OtherServerDetector(_ => new FakeSocket(), TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => detector.FindAsync(Sample.Adapter(), Xid, cancel.Token));
    }

    [Fact]
    public async Task Windows는_검사하는_동안만_68_규칙을_연다()
    {
        var runner = new FakeRunner();
        var inner = new OtherServerDetector(_ => new FakeSocket(), TimeSpan.FromMilliseconds(50));
        var detector = new WindowsOtherServerDetector(inner, runner, @"C:\Windows\System32\netsh.exe", @"C:\app.exe");
        await detector.FindAsync(Sample.Adapter(), Xid, default);
        Assert.Equal(["delete", "add", "delete"], runner.Calls.Select(c => c.Split(' ')[3]));
        Assert.Contains("localport=68", runner.Calls[1]);
        Assert.All(runner.Calls, c => Assert.Contains($"name=SimpleDhcp-DHCP-Probe-{Sample.WinId}", c));
    }

    [Fact]
    public async Task Windows_규칙을_열지_못하면_없음으로_단정하지_않는다()
    {
        var runner = new FakeRunner { Respond = (_, args) => args[2] == "add" ? new CommandResult(1, "", "") : null };
        var inner = new OtherServerDetector(_ => new FakeSocket(), TimeSpan.FromMilliseconds(50));
        var detector = new WindowsOtherServerDetector(inner, runner, @"C:\Windows\System32\netsh.exe", @"C:\app.exe");
        Assert.Equal(OtherServerStatus.Unknown, (await detector.FindAsync(Sample.Adapter(), Xid, default)).Status);
    }

    [Theory]
    [InlineData(0, OtherServerStatus.Unknown)]
    [InlineData(3, OtherServerStatus.NotFound)]
    public async Task firewalld가_켜져_있으면_없음으로_단정하지_않는다(int exit, OtherServerStatus expected)
    {
        var runner = new FakeRunner { Respond = (_, _) => new CommandResult(exit, "", "") };
        var inner = new OtherServerDetector(_ => new FakeSocket(), TimeSpan.FromMilliseconds(50));
        var detector = new LinuxOtherServerDetector(inner, runner, "/usr/bin/systemctl");
        Assert.Equal(expected, (await detector.FindAsync(Sample.Adapter("eth0"), Xid, default)).Status);
    }
}
