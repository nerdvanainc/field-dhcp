using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SimpleDhcp.Core.Services;

namespace SimpleDhcp.Core.Tests.Services;

public class PortScannerTests
{
    private static readonly IPAddress Local = IPAddress.Loopback;
    private static byte[] B(string s) => Encoding.ASCII.GetBytes(s);
    private static PortScanner Scanner(int concurrency = 8) => new(concurrency, TimeSpan.FromSeconds(1));
    private static Task<IReadOnlyList<ServiceInfo>> Scan(PortScanner scanner, params int[] ports)
        => scanner.ScanAsync(Local, ports, null, null, CancellationToken.None);

    private sealed class Collect<T> : IProgress<T>
    {
        public List<T> Items { get; } = [];
        public void Report(T value) { lock (Items) Items.Add(value); }
    }

    [Fact]
    public async Task 먼저_온_응답으로_판별하고_아무것도_보내지_않는다()
    {
        using var ssh = new TestServer(B("SSH-2.0-test\r\n"));
        using var telnet = new TestServer([0xFF, 0xFD, 0x18]);
        var result = await Scan(Scanner(), ssh.Port, telnet.Port);

        Assert.Equal(new ServiceInfo(ssh.Port, ServiceKind.Ssh, true, "SSH-2.0-test"), result.Single(r => r.Port == ssh.Port));
        Assert.Equal(new ServiceInfo(telnet.Port, ServiceKind.Telnet, true, null), result.Single(r => r.Port == telnet.Port));
        Assert.Empty((await ssh.SessionsAsync())[0]);
        Assert.Empty((await telnet.SessionsAsync())[0]);
    }

    [Fact]
    public async Task 응답이_없으면_HEAD를_보내_확인한다()
    {
        using var web = new TestServer(reply: B("HTTP/1.0 200 OK\r\nServer: test/1\r\n\r\n"));
        var result = await Scan(Scanner(), web.Port);

        Assert.Equal(new ServiceInfo(web.Port, ServiceKind.Http, true, "test/1"), Assert.Single(result));
        Assert.StartsWith("HEAD / HTTP/1.0\r\n", Encoding.ASCII.GetString((await web.SessionsAsync())[0]));
    }

    [Fact]
    public async Task 끝까지_말이_없으면_추정으로_남긴다()
    {
        using var mute = new TestServer();
        Assert.Equal(new ServiceInfo(mute.Port, ServiceKind.Unknown, false, null), Assert.Single(await Scan(Scanner(), mute.Port)));
    }

    [Fact]
    public async Task 접속만_하는_포트에는_한_바이트도_보내지_않는다()
    {
        using var server = new TestServer(B("SSH-2.0-test\r\n"));
        var scanner = Scanner();
        // 시험은 임시 포트만 쓰므로 그 포트를 접속 전용으로 지정한다
        scanner.ConnectOnly = port => port == server.Port;
        var watch = Stopwatch.StartNew();
        Assert.Equal(new ServiceInfo(server.Port, ServiceKind.Unknown, false, null), Assert.Single(await Scan(scanner, server.Port)));
        Assert.True(watch.ElapsedMilliseconds < 600, "should not wait for a banner");
        Assert.Empty((await server.SessionsAsync())[0]);
    }

    [Fact]
    public void 접속만_하는_기본_포트()
        => Assert.Equal([102, 443, 502, 515, 2404, 4840, 5007, 8443, 9100, 9101, 9102, 9103, 9600, 20000, 44818], Enumerable.Range(1, 65535).Where(Scanner().ConnectOnly));

    [Fact]
    public async Task 닫힌_포트는_빼고_포트_순으로_정렬한다()
    {
        using var a = new TestServer(B("SSH-2.0-a\r\n"));
        using var b = new TestServer(B("SSH-2.0-b\r\n"));
        using var c = new TestServer(B("SSH-2.0-c\r\n"));
        int[] open = [a.Port, b.Port, c.Port];
        var result = await Scan(Scanner(), [.. open.OrderDescending(), TestServer.ClosedPort(), a.Port]);
        Assert.Equal(open.Order(), result.Select(r => r.Port));
    }

    [Fact]
    public async Task 시간_초과는_닫힘이다()
    {
        var scanner = new PortScanner(4, TimeSpan.FromMilliseconds(100));
        scanner.Connect = async (_, _, token) => await Task.Delay(Timeout.Infinite, token);
        Assert.Empty(await Scan(scanner, 1, 2));
    }

    [Fact]
    public async Task 찾는_즉시_알리고_진행률을_알린다()
    {
        using var fast = new TestServer(B("SSH-2.0-fast\r\n"));
        using var slow = new TestServer();
        var found = new List<int>();
        var progress = new Collect<ScanProgress>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scan = Scanner().ScanAsync(Local, [slow.Port, fast.Port], progress,
            info => { found.Add(info.Port); first.TrySetResult(); }, CancellationToken.None);

        await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(scan.IsCompleted);
        Assert.Equal([fast.Port], found);
        await scan;
        Assert.Equal([fast.Port, slow.Port], found);
        Assert.Equal([new ScanProgress(1, 2), new ScanProgress(2, 2)], progress.Items);
    }

    [Fact]
    public async Task 구독자의_예외가_스캔을_멈추지_않는다()
    {
        using var a = new TestServer(B("SSH-2.0-a\r\n"));
        using var b = new TestServer(B("SSH-2.0-b\r\n"));
        var calls = 0;
        var result = await Scanner(1).ScanAsync(Local, [a.Port, b.Port], new Throwing(),
            _ => { calls++; throw new InvalidOperationException("subscriber"); }, CancellationToken.None);
        Assert.Equal(2, result.Count);
        Assert.Equal(2, calls);
    }

    private sealed class Throwing : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => throw new InvalidOperationException("progress");
    }

    [Fact]
    public async Task 동시_접속_수를_넘지_않는다()
    {
        var now = 0;
        var peak = 0;
        var gate = new Lock();
        var scanner = Scanner(3);
        scanner.Connect = async (_, _, token) =>
        {
            lock (gate) peak = Math.Max(peak, ++now);
            await Task.Delay(20, token);
            lock (gate) now--;
            throw new SocketException((int)SocketError.ConnectionRefused);
        };
        Assert.Empty(await Scan(scanner, [.. Enumerable.Range(1, 30)]));
        Assert.Equal(3, peak);
    }

    [Theory]
    [InlineData(SocketError.NoBufferSpaceAvailable)]
    [InlineData(SocketError.TooManyOpenSockets)]
    [InlineData(SocketError.AddressAlreadyInUse)]
    [InlineData(SocketError.AddressNotAvailable)]
    public async Task 로컬_소켓_부족은_다시_시도한다(SocketError error)
    {
        using var server = new TestServer(B("SSH-2.0-test\r\n"));
        var attempts = 0;
        var scanner = Scanner();
        var connect = scanner.Connect;
        scanner.Connect = (socket, end, token) => ++attempts <= 2 ? throw new SocketException((int)error) : connect(socket, end, token);
        Assert.Single(await Scan(scanner, server.Port));
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task 소켓_부족이_계속되면_닫힘으로_세지_않고_실패한다()
    {
        var scanner = Scanner();
        scanner.RetryDelay = TimeSpan.Zero;
        scanner.Connect = (_, _, _) => throw new SocketException((int)SocketError.NoBufferSpaceAvailable);
        await Assert.ThrowsAsync<SocketException>(() => Scan(scanner, 1, 2, 3));
    }

    [Fact]
    public async Task 취소하면_1초_안에_끝나고_접속을_닫는다()
    {
        using var server = new TestServer();
        using var cancel = new CancellationTokenSource();
        var scan = Scanner().ScanAsync(Local, [server.Port], null, null, cancel.Token);
        await Task.Delay(200);
        var watch = Stopwatch.StartNew();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        Assert.True(watch.ElapsedMilliseconds < 1000);
        // 서버 쪽 읽기가 끝나야 소켓이 닫힌 것이다
        Assert.Single(await server.SessionsAsync());
    }

    [Fact]
    public async Task 접속_중에도_취소한다()
    {
        using var cancel = new CancellationTokenSource(100);
        var scanner = new PortScanner(4, TimeSpan.FromSeconds(30));
        scanner.Connect = async (_, _, token) => await Task.Delay(Timeout.Infinite, token);
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => scanner.ScanAsync(Local, [.. Enumerable.Range(1, 100)], null, null, cancel.Token));
        Assert.True(watch.ElapsedMilliseconds < 1100);
    }

    [Fact]
    public async Task 빈_목록과_잘못된_인자()
    {
        Assert.Empty(await Scan(Scanner()));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Scan(Scanner(), 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Scan(Scanner(), 65536));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PortScanner(0, TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PortScanner(1, TimeSpan.Zero));
    }

    [Fact]
    public async Task 거절된_포트는_접속_제한_시간을_다_쓰지_않는다()
    {
        // 열었다 닫은 포트라 접속이 거절된다
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var found = await new PortScanner(1, TimeSpan.FromSeconds(10)).ScanAsync(IPAddress.Loopback, [port], null, null, default);

        Assert.Empty(found);
        Assert.True(watch.ElapsedMilliseconds < 1000, $"{watch.ElapsedMilliseconds} ms");
    }
}
