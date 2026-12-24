using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace SimpleDhcp.App.Services;

/// <summary>
/// 사용자별 단일 실행. 잠금 파일을 배타로 열어 두고(프로세스가 죽으면 OS가 풀어 주므로 남은 파일은 문제가 없다)
/// 두 번째 실행은 이름 있는 파이프로 먼저 뜬 쪽에 말을 전한다. 세 OS에서 같은 방식이다.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    public const string Show = "show", Quit = "quit";
    internal const string LockFileName = "instance.lock";

    private readonly FileStream? lockFile;
    private readonly string pipeName;
    private readonly CancellationTokenSource stop = new();

    private SingleInstance(FileStream? lockFile, string pipeName)
    {
        this.lockFile = lockFile;
        this.pipeName = pipeName;
    }

    /// <summary>다른 실행이 잠금을 쥐고 있으면 null.</summary>
    public static SingleInstance? TryAcquire(string directory)
    {
        var name = PipeName(directory);
        try
        {
            Directory.CreateDirectory(directory);
            var file = new FileStream(Path.Combine(directory, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new SingleInstance(file, name);
        }
        catch (IOException) when (Directory.Exists(directory))
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 폴더를 쓸 수 없어도 앱은 떠야 한다
            return new SingleInstance(null, name);
        }
    }

    // Unix에서 파이프는 임시 폴더의 소켓 파일이고 경로 길이 제한(약 104자)이 있어 이름을 짧게 만든다
    private static string PipeName(string directory)
    {
        var key = Environment.UserName + "|" + Path.GetFullPath(directory);
        return "sdhcp-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..12];
    }

    /// <summary>다른 실행이 보낸 말을 받기 시작한다. handler는 작업 스레드에서 불린다.</summary>
    public void Listen(Action<string> handler)
    {
        var token = stop.Token;
        var first = CreateServer(); // 돌아오기 전에 만들어 바로 오는 연결을 놓치지 않는다
        _ = Task.Run(() => ServeAsync(first, handler, token), CancellationToken.None);
    }

    private NamedPipeServerStream? CreateServer()
    {
        try
        {
            return new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Instance pipe unavailable: {0}", e.Message);
            return null;
        }
    }

    private async Task ServeAsync(NamedPipeServerStream? server, Action<string> handler, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                server ??= CreateServer();
                if (server is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancel).ConfigureAwait(false);
                    continue;
                }
                await server.WaitForConnectionAsync(cancel).ConfigureAwait(false);
                // 연결만 하고 말이 없는 상대가 수신을 막지 않게 제한 시간을 둔다
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                limit.CancelAfter(TimeSpan.FromSeconds(2));
                var buffer = new byte[16];
                var length = 0;
                int read;
                while (length < buffer.Length
                       && (read = await server.ReadAsync(buffer.AsMemory(length), limit.Token).ConfigureAwait(false)) > 0)
                    length += read;
                var command = Encoding.ASCII.GetString(buffer, 0, length);
                if (command is Show or Quit) handler(command);
                // 닫지 않고 연결만 끊는다. Unix에서 닫으면 그사이 대기열에 들어온 연결이 버려진다
                server.Disconnect();
                continue;
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            {
                System.Diagnostics.Trace.TraceWarning("Instance pipe error: {0}", e.Message);
            }
            server?.Dispose();
            server = null;
        }
        server?.Dispose();
    }

    /// <summary>먼저 뜬 실행에 말을 전한다. 받을 곳이 없으면 false.</summary>
    public static bool Send(string directory, string command, TimeSpan timeout)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName(directory), PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect((int)timeout.TotalMilliseconds);
            client.Write(Encoding.ASCII.GetBytes(command));
            client.Flush();
            return true;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        lockFile?.Dispose();
    }
}
