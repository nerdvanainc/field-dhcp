using System.Net;
using Microsoft.Extensions.Time.Testing;
using SimpleDhcp.Core.Tftp;
using static SimpleDhcp.Core.Tftp.TftpTransferState;

namespace SimpleDhcp.Core.Tests.Tftp;

public sealed class TftpServerTests : IAsyncDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeTimeProvider _time = new();
    private readonly List<TftpServer> _servers = [];
    private readonly List<TftpTestClient> _clients = [];
    private TftpEvents _events = null!;

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers) await server.DisposeAsync();
        foreach (var client in _clients) client.Dispose();
        _temp.Dispose();
    }

    private TftpServer Server(bool allowWrite = true, Func<IPAddress, bool>? allowed = null, long maxSize = TftpFolder.DefaultMaxFileSize,
        TimeSpan? idle = null)
    {
        var server = new TftpServer(IPAddress.Loopback, new TftpFolder(_temp.Root, maxSize), allowed ?? (_ => true), _time)
        {
            AllowWrite = allowWrite, IdleLimit = idle ?? TimeSpan.FromSeconds(60),
        };
        _servers.Add(server);
        _events = new(server);
        return server;
    }

    private TftpTestClient Client()
    {
        var client = new TftpTestClient();
        _clients.Add(client);
        return client;
    }

    private static byte[] Bytes(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++) data[i] = (byte)(i * 7 + i / 251);
        return data;
    }

    private static async Task<byte[]> Download(TftpTestClient client, int blockSize = 512)
    {
        var all = new MemoryStream();
        for (var block = 1; ; block++)
        {
            var data = await client.DataAsync(block);
            all.Write(data);
            client.Ack(block);
            if (data.Length < blockSize) return all.ToArray();
        }
    }

    private static async Task Upload(TftpTestClient client, byte[] data, int blockSize = 512)
    {
        for (var block = 1; ; block++)
        {
            var part = data.Skip((block - 1) * blockSize).Take(blockSize).ToArray();
            client.Data(block, part);
            await client.AckAsync(block);
            if (part.Length < blockSize) return;
        }
    }

    private async Task<TftpTransferEvent> Failed(string code)
    {
        var e = await _events.EndAsync();
        Assert.Equal((TftpTransferState.Failed, code), (e.State, e.ErrorCode!));
        return e;
    }

    // ---- 읽기 ----

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(512)]
    [InlineData(1300)]
    public async Task 파일을_보낸다(int length)
    {
        _temp.Write("fw.bin", Bytes(length));
        var server = Server();
        var client = Client();
        client.Request(server, "fw.bin");
        Assert.Equal(Bytes(length), await Download(client));

        var done = await _events.EndAsync();
        Assert.Equal((Completed, (long)length, (long?)length), (done.State, done.Bytes, done.TotalBytes));
        Assert.Equal("fw.bin", done.FileName);
        Assert.False(done.IsWrite);
        Assert.Equal(client.EndPoint, done.Remote);
        Assert.Equal(Started, _events.All[0].State);
        Assert.Equal(done.Id, _events.All[0].Id);
        Assert.NotEqual(client.Server!.Port, client.EndPoint.Port);
        Assert.Equal(IPAddress.Loopback, client.Server.Address);
    }

    [Fact]
    public async Task 마지막_블록이_정확히_blksize면_빈_자료를_더_보낸다()
    {
        _temp.Write("x", Bytes(16));
        var server = Server();
        var client = Client();
        client.Request(server, "x", options: new(8));
        Assert.Equal(new TftpOptions(8), (await client.ReceiveAsync<TftpOptionAck>()).Options);
        client.Ack(0);
        Assert.Equal(8, (await client.DataAsync(1)).Length);
        client.Ack(1);
        Assert.Equal(8, (await client.DataAsync(2)).Length);
        client.Ack(2);
        Assert.Empty(await client.DataAsync(3));
        client.Ack(3);
        Assert.Equal(Completed, (await _events.EndAsync()).State);
    }

    [Fact]
    public async Task 옵션을_확인해_주고_tsize에_파일_크기를_넣는다()
    {
        _temp.Write("x", Bytes(3000));
        var server = Server();
        var client = Client();
        client.Request(server, "x", options: new(65464, 0, 3));
        Assert.Equal(new TftpOptions(1428, 3000, 3), (await client.ReceiveAsync<TftpOptionAck>()).Options);
        client.Ack(0);
        Assert.Equal(Bytes(3000), await Download(client, 1428));
    }

    [Fact]
    public async Task 블록_번호는_65535_다음_0이다()
    {
        const int size = 8;
        var content = Bytes(size * 65537 + 3);
        _temp.Write("big", content);
        var server = Server();
        var client = Client();
        client.Request(server, "big", options: new(size));
        await client.ReceiveAsync<TftpOptionAck>();
        client.Ack(0);
        Assert.Equal(content, await Download(client, size));
        Assert.Equal(Completed, (await _events.EndAsync()).State);
    }

    [Fact]
    public async Task 중복_ACK에는_다시_보내지_않는다()
    {
        _temp.Write("x", Bytes(1100));
        var server = Server();
        var client = Client();
        client.Request(server, "x");
        await client.DataAsync(1);
        client.Ack(1);
        await client.DataAsync(2);
        client.Ack(1);
        client.Ack(1);
        client.Ack(9);
        await client.AssertSilentAsync();
        client.Ack(2);
        Assert.Equal(76, (await client.DataAsync(3)).Length);
    }

    [Fact]
    public async Task 응답이_없으면_1초마다_5번_다시_보내고_끝낸다()
    {
        _temp.Write("x", [1]);
        var server = Server();
        var client = Client();
        client.Request(server, "x");
        await client.DataAsync(1);
        for (var i = 0; i < 5; i++)
        {
            var (packet, elapsed) = await client.AdvanceUntilPacketAsync(_time, TimeSpan.FromSeconds(5));
            Assert.Equal(1, Assert.IsType<TftpData>(packet).Block);
            Assert.InRange(elapsed.TotalSeconds, 0.8, 2.5);
        }
        for (var i = 0; i < 30 && _events.All.All(e => e.State != TftpTransferState.Failed); i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(15);
        }
        await Failed("timeout");
        Assert.IsType<TftpError>(await client.ReceiveAsync());
        await client.AssertSilentAsync();
    }

    [Fact]
    public async Task timeout_옵션이_재전송_간격이_된다()
    {
        _temp.Write("x", [1]);
        var server = Server();
        var client = Client();
        client.Request(server, "x", options: new(Timeout: 4));
        await client.ReceiveAsync<TftpOptionAck>();
        var (packet, elapsed) = await client.AdvanceUntilPacketAsync(_time, TimeSpan.FromSeconds(10));
        Assert.IsType<TftpOptionAck>(packet);
        Assert.InRange(elapsed.TotalSeconds, 3.8, 5.5);
    }

    [Fact]
    public async Task 진행이_없으면_전체_제한으로_끝낸다()
    {
        _temp.Write("x", [1]);
        var server = Server(idle: TimeSpan.FromSeconds(10));
        var client = Client();
        client.Request(server, "x", options: new(Timeout: 255));
        await client.ReceiveAsync<TftpOptionAck>();
        var elapsed = 0;
        while (_events.All.All(e => e.State != TftpTransferState.Failed))
        {
            Assert.True(elapsed++ < 60, "not stalled");
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(15);
        }
        await Failed("stalled");
        Assert.IsType<TftpError>(await client.ReceiveAsync());
    }

    [Fact]
    public async Task 다른_포트의_패킷에는_ERROR_5를_보내고_계속한다()
    {
        _temp.Write("x", Bytes(700));
        var server = Server();
        var client = Client();
        var intruder = Client();
        client.Request(server, "x");
        await client.DataAsync(1);
        intruder.SendTo(new TftpAck(1), client.Server!);
        Assert.Equal(5, (await intruder.ReceiveAsync<TftpError>()).Code);
        intruder.SendTo(new TftpError(0, "die"), client.Server!);
        await intruder.AssertSilentAsync();
        client.Ack(1);
        Assert.Equal(188, (await client.DataAsync(2)).Length);
        client.Ack(2);
        Assert.Equal(Completed, (await _events.EndAsync()).State);
    }

    [Fact]
    public async Task 장비의_ERROR로_끝낸다()
    {
        _temp.Write("x", [1]);
        var server = Server();
        var client = Client();
        client.Request(server, "x", options: new(TransferSize: 0));
        await client.ReceiveAsync<TftpOptionAck>();
        client.Send(new TftpError(8, "no\u0007 thanks"));
        var e = await Failed("peer-error");
        Assert.Equal(["8", "no thanks"], e.ErrorArgs);
    }

    [Fact]
    public async Task netascii로_보낸다()
    {
        // 블록 경계(8바이트)에 CR LF가 갈리는 내용
        _temp.Write("t", "1234567\nab\rc\n"u8.ToArray());
        var server = Server();
        var client = Client();
        client.Request(server, "t", mode: TftpMode.NetAscii, options: new(8, 0));
        Assert.Equal(new TftpOptions(8), (await client.ReceiveAsync<TftpOptionAck>()).Options);
        client.Ack(0);
        Assert.Equal("1234567\r\nab\r\0c\r\n"u8.ToArray(), await Download(client, 8));
    }

    [Theory]
    [InlineData("none.bin", "not-found", 1)]
    [InlineData("../secret", "file-name", 2)]
    public async Task 열_수_없으면_ERROR를_보내고_요청한_이름을_알린다(string name, string code, int wire)
    {
        var server = Server();
        var client = Client();
        client.Request(server, name);
        Assert.Equal(wire, (await client.ReceiveAsync<TftpError>()).Code);
        var e = await Failed(code);
        Assert.Equal(name, e.FileName);
        Assert.Single(_events.All);
    }

    [Fact]
    public async Task 표시하는_이름은_정리한다()
    {
        var server = Server();
        var client = Client();
        client.Request(server, "a\u202Eb\u0001c");
        await client.ReceiveAsync<TftpError>();
        Assert.Equal("abc", (await Failed("file-name")).FileName);
    }

    [Fact]
    public async Task 지원하지_않는_방식()
    {
        var server = Server();
        var client = Client();
        client.Request(server, "x", mode: TftpMode.Unsupported);
        Assert.Equal(4, (await client.ReceiveAsync<TftpError>()).Code);
        await Failed("unsupported-mode");
    }

    [Fact]
    public async Task 허용하지_않은_상대와_요청이_아닌_것에는_응답하지_않는다()
    {
        _temp.Write("x", [1]);
        var server = Server(allowed: _ => false);
        var client = Client();
        client.Request(server, "x");
        client.Request(server, "none");
        await client.AssertSilentAsync();
        Assert.Empty(_events.All);

        var open = Server();
        open.HandleRequest(new TftpAck(1).ToBytes(), client.EndPoint);
        open.HandleRequest(new byte[] { 1 }, client.EndPoint);
        await client.AssertSilentAsync();
        Assert.Empty(_events.All);
    }

    [Fact]
    public async Task 같은_요청의_재전송은_새_전송을_만들지_않는다()
    {
        _temp.Write("x", [1]);
        var server = Server();
        var client = Client();
        var request = client.Request(server, "x");
        await client.DataAsync(1);
        server.HandleRequest(request, client.EndPoint);
        await client.AssertSilentAsync();
        Assert.Single(_events.All);
    }

    [Fact]
    public async Task 같은_포트의_다른_요청은_이전_전송을_대신한다()
    {
        _temp.Write("x", [1]);
        _temp.Write("y", [2]);
        var server = Server();
        var client = Client();
        client.Request(server, "x");
        await client.DataAsync(1);
        client.Request(server, "y");
        Assert.Equal(new byte[] { 2 }, await client.DataAsync(1));
        Assert.Equal("x", (await _events.WaitAsync(e => e.ErrorCode == "replaced")).FileName);
        client.Ack(1);
        await _events.WaitAsync(e => e.State == Completed && e.FileName == "y");
    }

    [Fact]
    public async Task 동시_전송은_8개까지다()
    {
        _temp.Write("x", [1]);
        var server = Server();
        var clients = Enumerable.Range(0, 8).Select(_ => Client()).ToList();
        foreach (var c in clients)
        {
            c.Request(server, "x");
            await c.DataAsync(1);
        }
        var ninth = Client();
        ninth.Request(server, "x");
        Assert.Equal(0, (await ninth.ReceiveAsync<TftpError>()).Code);
        await _events.WaitAsync(e => e.ErrorCode == "busy");

        clients[0].Ack(1);
        await _events.WaitAsync(e => e.State == Completed);
        ninth.Request(server, "x");
        await ninth.DataAsync(1);
    }

    [Fact]
    public async Task 진행_알림은_초당_4번_이하다()
    {
        _temp.Write("x", Bytes(8 * 40));
        var server = Server();
        var client = Client();
        client.Request(server, "x", options: new(8));
        await client.ReceiveAsync<TftpOptionAck>();
        client.Ack(0);
        for (var block = 1; block <= 40; block++)
        {
            await client.DataAsync(block);
            _time.Advance(TimeSpan.FromMilliseconds(100));
            client.Ack(block);
        }
        await client.DataAsync(41);
        client.Ack(41);
        await _events.EndAsync();
        var progress = _events.All.Where(e => e.State == Progress).ToList();
        // 가짜 시간 4초 동안이다
        Assert.InRange(progress.Count, 8, 16);
        Assert.All(progress.Zip(progress.Skip(1)), p => Assert.True(p.Second.Elapsed - p.First.Elapsed >= TimeSpan.FromMilliseconds(250)));
    }

    [Fact]
    public async Task 종료하면_전송을_끝내고_알린다()
    {
        var server = Server();
        var client = Client();
        client.Request(server, "up", write: true);
        await client.AckAsync(0);
        client.Data(1, Bytes(512));
        await client.AckAsync(1);
        await server.DisposeAsync();
        await Failed("stopped");
        Assert.IsType<TftpError>(await client.ReceiveAsync());
        Assert.Empty(_temp.Files());
        client.Request(server, "up", write: true);
        await client.AssertSilentAsync();
    }

    // ---- 받기 ----

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(1024)]
    public async Task 파일을_받는다(int length)
    {
        var server = Server();
        var client = Client();
        client.Request(server, "/up.bin", write: true);
        await client.AckAsync(0);
        await Upload(client, Bytes(length));
        var done = await _events.EndAsync();
        Assert.Equal((Completed, (long)length, true), (done.State, done.Bytes, done.IsWrite));
        Assert.Equal(["up.bin"], _temp.Files());
        Assert.Equal(Bytes(length), File.ReadAllBytes(Path.Combine(_temp.Root, "up.bin")));
    }

    [Fact]
    public async Task 받기는_기본으로_꺼져_있다()
    {
        await using var server = new TftpServer(IPAddress.Loopback, new TftpFolder(_temp.Root), _ => true, _time);
        Assert.False(server.AllowWrite);
        _events = new(server);
        var client = Client();
        client.Request(server, "up", write: true);
        Assert.Equal(2, (await client.ReceiveAsync<TftpError>()).Code);
        await Failed("write-disabled");
        Assert.Empty(_temp.Files());
    }

    [Fact]
    public async Task 있는_파일은_받지_않는다()
    {
        _temp.Write("x", [7]);
        var server = Server();
        var client = Client();
        client.Request(server, "x", write: true);
        Assert.Equal(6, (await client.ReceiveAsync<TftpError>()).Code);
        await Failed("exists");
    }

    [Fact]
    public async Task 받기_옵션과_tsize()
    {
        var server = Server();
        var client = Client();
        client.Request(server, "x", write: true, options: new(1428, 2000, 2));
        Assert.Equal(new TftpOptions(1428, 2000, 2), (await client.ReceiveAsync<TftpOptionAck>()).Options);
        await Upload(client, Bytes(2000), 1428);
        Assert.Equal(2000, (await _events.EndAsync()).TotalBytes);
    }

    [Fact]
    public async Task 받는_블록_번호도_0으로_넘어간다()
    {
        const int size = 8;
        var content = Bytes(size * 65537 + 3);
        var server = Server();
        var client = Client();
        client.Request(server, "x", write: true, options: new(size));
        await client.ReceiveAsync<TftpOptionAck>();
        await Upload(client, content, size);
        Assert.Equal(Completed, (await _events.EndAsync()).State);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(_temp.Root, "x")));
    }

    [Fact]
    public async Task 중복_자료는_다시_확인만_하고_쓰지_않는다()
    {
        var server = Server();
        var client = Client();
        client.Request(server, "x", write: true);
        await client.AckAsync(0);
        client.Data(1, Bytes(512));
        await client.AckAsync(1);
        client.Data(1, Bytes(512));
        await client.AckAsync(1);
        client.Data(3, [9]);
        await client.AssertSilentAsync();
        client.Data(2, [5]);
        await client.AckAsync(2);
        await _events.EndAsync();
        Assert.Equal([.. Bytes(512), 5], File.ReadAllBytes(Path.Combine(_temp.Root, "x")));
    }

    [Fact]
    public async Task 마지막_ACK_뒤에도_남아_중복_자료에_다시_답한다()
    {
        var server = Server();
        var client = Client();
        client.Request(server, "x", write: true);
        await client.AckAsync(0);
        client.Data(1, [1]);
        await client.AckAsync(1);
        await _events.EndAsync();
        _time.Advance(TimeSpan.FromSeconds(1));
        client.Data(1, [1]);
        await client.AckAsync(1);
        Assert.Single(_events.All, e => e.State == Completed);
    }

    [Fact]
    public async Task 받기도_ACK를_다시_보내다가_포기하고_임시_파일을_지운다()
    {
        var server = Server();
        var client = Client();
        client.Request(server, "x", write: true);
        await client.AckAsync(0);
        client.Data(1, Bytes(512));
        await client.AckAsync(1);
        for (var i = 0; i < 5; i++)
        {
            var (packet, _) = await client.AdvanceUntilPacketAsync(_time, TimeSpan.FromSeconds(5));
            Assert.Equal(new TftpAck(1), packet);
        }
        var error = await client.AdvanceUntilPacketAsync(_time, TimeSpan.FromSeconds(5));
        Assert.IsType<TftpError>(error.Packet);
        await Failed("timeout");
        Assert.Empty(_temp.Files());
    }

    [Fact]
    public async Task 중단하면_임시_파일을_지운다()
    {
        var server = Server();
        var client = Client();
        client.Request(server, "x", write: true);
        await client.AckAsync(0);
        client.Data(1, Bytes(512));
        await client.AckAsync(1);
        Assert.Single(_temp.Files());
        client.Send(new TftpError(0, "abort"));
        await Failed("peer-error");
        Assert.Empty(_temp.Files());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 크기_상한(bool announced)
    {
        var server = Server(maxSize: 600);
        var client = Client();
        client.Request(server, "x", write: true, options: announced ? new(TransferSize: 601) : null);
        if (!announced)
        {
            await client.AckAsync(0);
            client.Data(1, Bytes(512));
            await client.AckAsync(1);
            client.Data(2, Bytes(512));
        }
        Assert.Equal(3, (await client.ReceiveAsync<TftpError>()).Code);
        await Failed("too-large");
        Assert.Empty(_temp.Files());
    }

    [Fact]
    public async Task 약속보다_큰_자료는_오류다()
    {
        var server = Server();
        var client = Client();
        client.Request(server, "x", write: true);
        await client.AckAsync(0);
        client.Data(1, Bytes(513));
        Assert.Equal(4, (await client.ReceiveAsync<TftpError>()).Code);
        await Failed("protocol");
        Assert.Empty(_temp.Files());
    }

    [Fact]
    public async Task netascii로_받으면_블록에_걸친_CR도_바꾼다()
    {
        var server = Server();
        var client = Client();
        client.Request(server, "t", write: true, mode: TftpMode.NetAscii, options: new(8));
        await client.ReceiveAsync<TftpOptionAck>();
        // 1블록 끝의 CR 뒤에 LF, 2블록 끝의 CR 뒤에 NUL, 마지막은 짝 없는 CR
        await Upload(client, "1234567\r\nabcdef\r\0x\r\ry\r"u8.ToArray(), 8);
        await _events.EndAsync();
        Assert.Equal("1234567\nabcdef\rx\r\ry\r"u8.ToArray(), File.ReadAllBytes(Path.Combine(_temp.Root, "t")));
    }
}
