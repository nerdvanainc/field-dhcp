using System.Diagnostics;
using System.Text;

namespace SimpleDhcp.Platform;

/// <summary>권한 프로세스에서 쓰므로 PATH를 뒤지지 않고 절대 경로만 실행한다.</summary>
public sealed class CommandRunner(TimeSpan? timeout = null) : ICommandRunner
{
    private const int MaxOutput = 1 << 20;
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(30);

    public async Task<CommandResult> RunAsync(string file, IReadOnlyList<string> args, CancellationToken cancel)
    {
        if (!Path.IsPathFullyQualified(file)) throw new ArgumentException("Command path must be absolute", nameof(file));
        cancel.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(file)!,
        };
        foreach (var a in args) info.ArgumentList.Add(a);
        if (!OperatingSystem.IsWindows())
        {
            // 출력 해석이 언어 설정에 흔들리지 않게 하고, 자식이 다른 곳의 프로그램을 부르지 않게 한다
            info.Environment["LC_ALL"] = "C";
            info.Environment["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin";
        }

        using var process = Process.Start(info) ?? throw new IOException("Cannot start command");
        process.StandardInput.Close();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(_timeout);
        try
        {
            var output = ReadAsync(process.StandardOutput, limit.Token);
            var error = ReadAsync(process.StandardError, limit.Token);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            return new CommandResult(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            cancel.ThrowIfCancellationRequested();
            throw new TimeoutException($"Command timed out: {Path.GetFileName(file)}");
        }
    }

    // 파이프가 차서 멈추지 않도록 끝까지 읽되 보관하는 양만 제한한다
    private static async Task<string> ReadAsync(StreamReader reader, CancellationToken cancel)
    {
        var result = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
            result.Append(buffer, 0, Math.Min(count, MaxOutput - result.Length));
        return result.ToString();
    }
}
