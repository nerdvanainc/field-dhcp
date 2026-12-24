using System.Globalization;
using System.Runtime.InteropServices;

namespace SimpleDhcp.Platform;

/// <param name="AllowExplicitUid">
/// sudo로 시험할 때처럼 PKEXEC_UID가 없는 경우 --uid를 받는다. 명령줄 도구에서만 켠다.
/// </param>
public sealed record HelperOptions(bool AllowExplicitUid = false);

/// <summary>
/// 권한 프로세스의 진입점. 인자: --helper --pipe &lt;이름 또는 경로&gt; --parent &lt;pid&gt; [--uid &lt;n&gt;].
/// 종료 코드: 0 정상, 1 예기치 못한 오류, 2 잘못된 인자, 3 접속 또는 상대 확인 실패.
/// </summary>
public static class HelperHost
{
    private const int Ok = 0, Unexpected = 1, BadArguments = 2, ConnectFailed = 3;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);

    public static async Task<int> RunAsync(string[] args, HelperOptions? options = null)
    {
        using var shutdown = new CancellationTokenSource();
        IServerControl? session = null;
        void Shutdown(PosixSignalContext context)
        {
            context.Cancel = true;
            shutdown.Cancel();
        }
        // 터미널의 Ctrl+C는 화면 프로세스에도 간다. 연결은 두고 중지만 해서 결과를 전한다
        void Interrupt(PosixSignalContext context)
        {
            context.Cancel = true;
            _ = session?.StopAsync();
        }

        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Shutdown);
        using var hang = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Shutdown);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Interrupt);
        using var quit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, Interrupt);
        try
        {
            return await RunAsync(args, options ?? new HelperOptions(), Environment.GetEnvironmentVariable,
                PlatformServices.CreateServerSession, created => session = created, shutdown.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Helper failed: {e.GetType().Name}");
            return Unexpected;
        }
    }

    internal static async Task<int> RunAsync(
        string[] args, HelperOptions options, Func<string, string?> environment, Func<IServerControl> createSession,
        Action<IServerControl>? created, CancellationToken shutdown)
    {
        if (!TryParse(args, options, out var pipe, out var parent, out var explicitUid)) return BadArguments;
        uint uid = 0;
        if (!OperatingSystem.IsWindows())
        {
            if (ExpectedUid(environment("PKEXEC_UID"), explicitUid, options.AllowExplicitUid) is not { } expected)
                return BadArguments;
            uid = expected;
        }

        Stream? stream;
        try
        {
            using var timeout = new CancellationTokenSource(ConnectTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(shutdown, timeout.Token);
            stream = await IpcEndpoint.ConnectAsync(pipe, parent, uid, linked.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or OperationCanceledException
            or UnauthorizedAccessException or TimeoutException or ArgumentException)
        {
            return ConnectFailed;
        }
        if (stream is null) return ConnectFailed;

        await using (stream.ConfigureAwait(false))
        {
            // 상대를 확인한 뒤에야 서버를 만든다
            var session = createSession();
            created?.Invoke(session);
            await HelperConnection.RunAsync(stream, session, shutdown).ConfigureAwait(false);
        }
        return Ok;
    }

    /// <summary>pkexec가 넣은 값이 먼저다. 없으면 허용된 경우에만 인자를 쓴다.</summary>
    internal static uint? ExpectedUid(string? pkexecUid, uint? explicitUid, bool allowExplicit)
    {
        if (pkexecUid is not null)
            return uint.TryParse(pkexecUid, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ? uid : null;
        return allowExplicit ? explicitUid : null;
    }

    private static bool TryParse(string[] args, HelperOptions options, out string pipe, out int parent, out uint? uid)
    {
        pipe = "";
        parent = 0;
        uid = null;
        if (args.Length is not (5 or 7) || args[0] != "--helper" || args[1] != "--pipe" || args[3] != "--parent") return false;
        pipe = args[2];
        if (pipe.Length == 0 || !int.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out parent) || parent <= 0)
            return false;
        if (args.Length == 5) return true;
        if (!options.AllowExplicitUid || args[5] != "--uid"
            || !uint.TryParse(args[6], NumberStyles.None, CultureInfo.InvariantCulture, out var value)) return false;
        uid = value;
        return true;
    }
}
