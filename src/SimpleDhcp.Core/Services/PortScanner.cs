using System.Net;
using System.Net.Sockets;

namespace SimpleDhcp.Core.Services;

/// <summary>장비 하나의 TCP 포트를 확인한다. 로그인은 시도하지 않는다.</summary>
public sealed class PortScanner
{
    private const int BannerLimit = 256;
    // Server 머리글이 잘리지 않도록 HTTP 응답은 더 읽는다
    private const int ReplyLimit = 1024;
    private const int MaxAttempts = 60;
    private static readonly TimeSpan BannerWait = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan ReplyWait = TimeSpan.FromMilliseconds(1500);
    // 첫 조각을 받은 뒤 이어지는 조각을 기다리는 시간
    private static readonly TimeSpan NextWait = TimeSpan.FromMilliseconds(100);

    private readonly int concurrency;
    private readonly TimeSpan connectTimeout;

    public PortScanner(int concurrency, TimeSpan connectTimeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(concurrency, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(connectTimeout, TimeSpan.Zero);
        this.concurrency = concurrency;
        this.connectTimeout = connectTimeout;
    }

    /// <summary>시험용: 접속, 접속 전용 포트, 재시도 간격을 대체한다.</summary>
    internal Func<Socket, IPEndPoint, CancellationToken, ValueTask> Connect { get; set; } =
        static (socket, end, token) => socket.ConnectAsync(end, token);
    internal Func<int, bool> ConnectOnly { get; set; } = BannerClassifier.IsConnectOnly;
    internal TimeSpan? RetryDelay { get; set; }

    /// <summary>
    /// 열린 포트를 포트 순으로 돌려준다. 거절과 시간 초과는 닫힘이다.
    /// found와 progress는 작업 스레드에서 한 번에 하나씩 부르며, 거기서 난 예외는 무시한다.
    /// 로컬 소켓 부족이 풀리지 않으면 SocketException을 던진다.
    /// </summary>
    public async Task<IReadOnlyList<ServiceInfo>> ScanAsync(IPAddress address, IReadOnlyList<int> ports,
        IProgress<ScanProgress>? progress, Action<ServiceInfo>? found, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(address);
        var list = ports.Distinct().ToArray();
        foreach (var port in list)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(port, 1, nameof(ports));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535, nameof(ports));
        }
        cancel.ThrowIfCancellationRequested();

        var results = new List<ServiceInfo>();
        var report = new Lock();
        var next = -1;
        var done = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);

        async Task WorkAsync()
        {
            try
            {
                int i;
                while ((i = Interlocked.Increment(ref next)) < list.Length)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    var info = await ScanPortAsync(new IPEndPoint(address, list[i]), stop.Token).ConfigureAwait(false);
                    lock (report)
                    {
                        if (info is not null)
                        {
                            results.Add(info);
                            Safely(() => found?.Invoke(info));
                        }
                        var progressed = new ScanProgress(++done, list.Length);
                        Safely(() => progress?.Report(progressed));
                    }
                }
            }
            catch
            {
                // 하나가 실패하면 나머지도 멈춘다
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        var workers = Enumerable.Range(0, Math.Min(concurrency, list.Length)).Select(_ => Task.Run(WorkAsync)).ToArray();
        try
        {
            // 모든 작업이 끝난 뒤에 돌아가므로 열린 소켓이 남지 않는다
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 안에서 연결한 토큰이 아니라 호출자의 토큰으로 알린다
            cancel.ThrowIfCancellationRequested();
            throw;
        }
        return results.OrderBy(r => r.Port).ToList();
    }

    private static void Safely(Action notify)
    {
        try { notify(); }
        catch (Exception) { /* 구독자의 오류로 스캔을 멈추지 않는다 */ }
    }

    private async Task<ServiceInfo?> ScanPortAsync(IPEndPoint end, CancellationToken cancel)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var socket = new Socket(end.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                DisableSynRetry(socket);
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    limit.CancelAfter(connectTimeout);
                    await Connect(socket, end, limit.Token).ConfigureAwait(false);
                }
                return await IdentifyAsync(socket, end.Port, cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancel.ThrowIfCancellationRequested();
                return null;
            }
            catch (SocketException e) when (IsLocalShortage(e.SocketErrorCode))
            {
                if (attempt >= MaxAttempts) throw;
                await Task.Delay(RetryDelay ?? TimeSpan.FromMilliseconds(Math.Min(100 * attempt, 1000)), cancel).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                cancel.ThrowIfCancellationRequested();
                return null;
            }
        }
    }

    /// <summary>
    /// Windows는 거절당해도 SYN을 다시 보내 닫힌 포트마다 약 2초가 걸린다. 재전송을 꺼서 바로 알게 한다.
    /// </summary>
    private static void DisableSynRetry(Socket socket)
    {
        if (!OperatingSystem.IsWindows()) return;
        const int SioTcpInitialRto = unchecked((int)0x98000011);
        // TCP_INITIAL_RTO_PARAMETERS { USHORT Rtt = 0xFFFF(기본값); UCHAR MaxSynRetransmissions = 0xFE(재전송 안 함) }
        try { socket.IOControl(SioTcpInitialRto, [0xFF, 0xFF, 0xFE, 0], null); }
        catch (SocketException) { /* 지원하지 않으면 느릴 뿐이다 */ }
    }

    // 장비가 아니라 이 PC의 사정으로 접속을 시작하지 못한 경우
    private static bool IsLocalShortage(SocketError error) => error is SocketError.NoBufferSpaceAvailable
        or SocketError.TooManyOpenSockets or SocketError.AddressAlreadyInUse or SocketError.AddressNotAvailable;

    private async Task<ServiceInfo> IdentifyAsync(Socket socket, int port, CancellationToken cancel)
    {
        if (ConnectOnly(port)) return BannerClassifier.Classify(port, default, default);

        var (banner, closed) = await ReadAsync(socket, BannerLimit, BannerWait, cancel).ConfigureAwait(false);
        byte[] reply = [];
        if (banner.Length == 0 && !closed)
        {
            try
            {
                await socket.SendAsync("HEAD / HTTP/1.0\r\n\r\n"u8.ToArray(), SocketFlags.None, cancel).ConfigureAwait(false);
                (reply, _) = await ReadAsync(socket, ReplyLimit, ReplyWait, cancel).ConfigureAwait(false);
            }
            catch (SocketException) { /* 끊겼어도 열린 포트다 */ }
        }
        return BannerClassifier.Classify(port, banner, reply);
    }

    /// <summary>첫 자료를 wait까지 기다리고, 온 뒤에는 잠깐 더 모은다. Closed는 상대가 접속을 끝냈다는 뜻이다.</summary>
    private static async Task<(byte[] Data, bool Closed)> ReadAsync(Socket socket, int limit, TimeSpan wait, CancellationToken cancel)
    {
        var buffer = new byte[limit];
        var length = 0;
        var closed = false;
        using var total = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        total.CancelAfter(wait);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
        try
        {
            while (length < limit)
            {
                var n = await socket.ReceiveAsync(buffer.AsMemory(length), SocketFlags.None, idle.Token).ConfigureAwait(false);
                if (n == 0) { closed = true; break; }
                length += n;
                idle.CancelAfter(NextWait);
            }
        }
        catch (OperationCanceledException) { cancel.ThrowIfCancellationRequested(); }
        catch (SocketException) { closed = true; }
        return (buffer[..length], closed);
    }
}
