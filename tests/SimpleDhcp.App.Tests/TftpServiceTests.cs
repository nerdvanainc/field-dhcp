using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using SimpleDhcp.App.Services;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Tftp;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.Tests;

/// <summary>화면 프로세스의 TFTP. 127.0.0.1의 임시 포트만 쓰며 69번은 열지 않는다.</summary>
public sealed class TftpServiceTests : IAsyncLifetime
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("sdhcp-app-tftp-");
    private readonly FakeControl _control = new();
    private readonly TftpService _service;
    private readonly List<TftpUpdate> _updates = [];
    private readonly Socket _client = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly byte[] _buffer = new byte[65536];
    private EndPoint _peer = new IPEndPoint(IPAddress.Loopback, 0);

    public TftpServiceTests()
    {
        _service = new TftpService(_control, TimeProvider.System);
        _service.Transfer += u => { lock (_updates) _updates.Add(u); };
        _client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _service.StopAllAsync();
        _service.Dispose();
        _client.Dispose();
        _folder.Delete(true);
    }

    private IPEndPoint Me => (IPEndPoint)_client.LocalEndPoint!;

    private void Serve(bool allowWrite = false, string id = "eth")
    {
        _service.Prepare(id, IPAddress.Loopback, _folder.FullName, allowWrite);
        _control.Set(id, SessionState.Running);
    }

    private void Lease(string ip = "127.0.0.1", string id = "eth", LeaseEventKind kind = LeaseEventKind.Granted,
        TimeSpan? life = null)
        => _control.LeaseOn(id, kind, new Lease(new MacAddress(0x020000000099), IPAddress.Parse(ip), null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + (life ?? TimeSpan.FromHours(1))));

    private void Ask(string name, bool write = false, string id = "eth")
        => _control.Ask(id, Me, new TftpRequest(write, name, TftpMode.Octet, new(1428)).ToBytes());

    private async Task<TftpPacket> ReceiveAsync()
    {
        using var timeout = new CancellationTokenSource(Limit);
        var result = await _client.ReceiveFromAsync(_buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), timeout.Token);
        _peer = result.RemoteEndPoint;
        Assert.True(TftpPacket.TryParse(_buffer.AsSpan(0, result.ReceivedBytes), out var packet));
        return packet!;
    }

    private void Send(TftpPacket packet) => _client.SendTo(packet.ToBytes(), _peer);

    private async Task Silent()
    {
        using var timeout = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await _client.ReceiveFromAsync(_buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), timeout.Token));
    }

    private TftpUpdate[] Updates { get { lock (_updates) return [.. _updates]; } }

    private Task Ended() => Harness.Until(() => Updates.Any(u =>
        u.Transfer.State is TftpTransferState.Completed or TftpTransferState.Failed));

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // 만료됨
    public async Task 서버를_다시_켜도_임대가_남은_장비는_받는다(bool valid)
    {
        File.WriteAllBytes(Path.Combine(_folder.FullName, "fw.bin"), [1, 2, 3]);
        var now = DateTimeOffset.UtcNow;
        _service.Prepare("eth", IPAddress.Loopback, _folder.FullName, false,
            [new Lease(new MacAddress(0x020000000099), IPAddress.Loopback, null, now.AddHours(-2), now.AddHours(valid ? 1 : -1))]);
        _control.Set("eth", SessionState.Running);
        Ask("fw.bin");
        if (valid) Assert.IsType<TftpOptionAck>(await ReceiveAsync());
        else await Silent();
    }

    [Fact]
    public async Task 거절한_요청은_장비마다_한_번_이유와_함께_알린다()
    {
        Serve();
        Ask("a.bin");
        Ask("b.bin");
        await Silent();
        var refused = Assert.Single(Updates).Transfer;
        Assert.Equal((TftpTransferState.Failed, "not-allowed", "a.bin", Me),
            (refused.State, refused.ErrorCode, refused.FileName, refused.Remote));
    }

    [Fact]
    public async Task 장비가_받아_간_파일의_해시가_같다()
    {
        var data = RandomNumberGenerator.GetBytes(200_000);
        File.WriteAllBytes(Path.Combine(_folder.FullName, "fw.bin"), data);
        Serve();
        Lease();
        Ask("fw.bin");
        Assert.IsType<TftpOptionAck>(await ReceiveAsync());
        Send(new TftpAck(0));
        var got = new MemoryStream();
        while (true)
        {
            var block = Assert.IsType<TftpData>(await ReceiveAsync());
            got.Write(block.Payload.Span);
            Send(new TftpAck(block.Block));
            if (block.Payload.Length < 1428) break;
        }
        Assert.Equal(SHA256.HashData(data), SHA256.HashData(got.ToArray()));
        await Ended();
        var last = Updates[^1];
        Assert.Equal(("eth", TftpTransferState.Completed, (long)data.Length, "fw.bin"),
            (last.AdapterId, last.Transfer.State, last.Transfer.Bytes, last.Transfer.FileName));
    }

    [Fact]
    public async Task 장비가_올린_파일의_해시가_같다()
    {
        var data = RandomNumberGenerator.GetBytes(150_001);
        Serve(allowWrite: true);
        Lease();
        Ask("backup.cfg", write: true);
        Assert.IsType<TftpOptionAck>(await ReceiveAsync());
        ushort block = 0;
        for (var at = 0; ; at += 1428)
        {
            var part = data.AsMemory(at, Math.Min(1428, data.Length - at));
            Send(new TftpData(++block, part));
            Assert.Equal(new TftpAck(block), await ReceiveAsync());
            if (part.Length < 1428) break;
        }
        Assert.Equal(SHA256.HashData(data), SHA256.HashData(File.ReadAllBytes(Path.Combine(_folder.FullName, "backup.cfg"))));
    }

    [Fact]
    public async Task 받기를_허용하지_않으면_거절한다()
    {
        Serve();
        Lease();
        Ask("x", write: true);
        Assert.IsType<TftpError>(await ReceiveAsync());
        await Ended();
        Assert.Equal("write-disabled", Updates[^1].Transfer.ErrorCode);
        Assert.Empty(_folder.GetFiles());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 어댑터가_멈추면_전송을_끊고_임시_파일을_지운다(bool exit)
    {
        Serve(allowWrite: true);
        Lease();
        Ask("up.bin", write: true);
        await ReceiveAsync();
        Send(new TftpData(1, new byte[1428]));
        await ReceiveAsync();
        Assert.Single(_folder.GetFiles("*.part"));

        if (exit) await _service.StopAllAsync();
        else _control.Set("eth", SessionState.Stopped);
        Assert.IsType<TftpError>(await ReceiveAsync());
        await _service.StopAllAsync();
        Assert.Empty(_folder.GetFiles());
        Assert.False(_service.IsServing);
        Ask("up.bin", write: true);
        await Silent();
    }

    [Fact]
    public async Task 이_어댑터에서_지금_IP를_받은_장비만_허용한다()
    {
        File.WriteAllText(Path.Combine(_folder.FullName, "a"), "a");
        Serve();
        var me = IPAddress.Loopback;
        Assert.False(_service.IsAllowed("eth", me));
        Ask("a");
        await Silent();
        Assert.Equal("not-allowed", Assert.Single(Updates).Transfer.ErrorCode); // 보내지 않고 이유만 보인다

        Lease(id: "usb");
        Assert.False(_service.IsAllowed("eth", me));
        Lease();
        Assert.True(_service.IsAllowed("eth", me));
        // 다른 어댑터로 옮겨 갔다
        Assert.False(_service.IsAllowed("usb", me));
        Lease(kind: LeaseEventKind.Released);
        Assert.False(_service.IsAllowed("eth", me));
        Lease(life: TimeSpan.FromSeconds(-1));
        Assert.False(_service.IsAllowed("eth", me));
        Lease(kind: LeaseEventKind.Renewed);
        Assert.True(_service.IsAllowed("eth", me));
        // 같은 장비가 다른 IP를 받으면 앞의 것은 끝이다
        Lease("127.0.0.2");
        Assert.False(_service.IsAllowed("eth", me));
        Lease();
        _control.Set("eth", SessionState.Stopped);
        Assert.False(_service.IsAllowed("eth", me));
    }

    [Fact]
    public void 직접_연결한_고정_IP_장비는_따로_허용할_수_있다()
    {
        var linked = IPAddress.Parse("192.168.0.10");
        _service.IsLinkedDevice = (id, address) => id == "eth" && address.Equals(linked);
        Assert.True(_service.IsAllowed("eth", linked));
        Assert.False(_service.IsAllowed("usb", linked));
    }

    [Theory]
    [InlineData(ErrorCodes.TftpPortInUse)]
    [InlineData(ErrorCodes.TftpFirewallFailed)]
    [InlineData(ErrorCodes.TftpServerFailed)]
    public void 권한_쪽이_TFTP를_끄면_함께_끈다(string code)
    {
        Serve();
        Assert.True(_service.IsServing);
        _control.FailOn("usb", code);
        Assert.True(_service.IsServing);
        _control.FailOn("eth", code);
        Assert.False(_service.IsServing);
    }
}
