using System.Globalization;

namespace SimpleDhcp.Platform;

/// <summary>통로를 열고 권한 프로세스를 띄운 뒤 제한 시간 안에 접속을 기다린다.</summary>
internal sealed class HelperConnector(
    Func<IIpcListener> listen, Func<IReadOnlyList<string>, IHelperProcess> start, TimeSpan timeout, TimeProvider time,
    IReadOnlyList<string>? extraArgs = null)
{
    public async Task<HelperLink> ConnectAsync(CancellationToken cancel)
    {
        using var listener = listen();
        string[] args = ["--helper", "--pipe", listener.Address, "--parent",
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture), .. extraArgs ?? []];

        // UAC 창이 떠 있는 동안 Start가 막히므로 따로 돌린다
        var launch = Task.Run(() => start(args), CancellationToken.None);
        IHelperProcess process;
        try
        {
            process = await launch.WaitAsync(cancel).ConfigureAwait(false);
        }
        catch (ElevationException e)
        {
            return e.Code is null ? new(null, null) : Failed(e.Code);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Failed(ErrorCodes.HelperLaunchFailed, e.GetType().Name);
        }

        using (process)
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            var accept = listener.AcceptAsync(process.Id, stop.Token);
            var exit = process.WaitForExitAsync(stop.Token);
            var delay = Task.Delay(timeout, time, stop.Token);
            var first = await Task.WhenAny(accept, exit, delay).ConfigureAwait(false);
            // 권한이 다른 프로세스의 종료를 지켜볼 수 없으면 접속과 제한 시간만 기다린다
            if (first == exit && exit.IsFaulted) first = await Task.WhenAny(accept, delay).ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
            // 끝난 것과 동시에 접속이 이루어졌을 수 있다
            await ((Task)accept).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (cancel.IsCancellationRequested && accept.IsCompletedSuccessfully && accept.Result is { } late)
                await late.DisposeAsync().ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();

            if (accept.IsCompletedSuccessfully)
                return accept.Result is { } stream ? new(stream, null) : Failed(ErrorCodes.HelperPeerRejected);
            if (first == accept) return Failed(ErrorCodes.HelperLaunchFailed, accept.Exception?.InnerException?.GetType().Name ?? "");
            if (first == exit && exit.IsCompletedSuccessfully)
                return process.IsCancelledExit(exit.Result) ? new(null, null)
                    : Failed(ErrorCodes.HelperExited, exit.Result.ToString(CultureInfo.InvariantCulture));
            return Failed(ErrorCodes.HelperTimeout);
        }
    }

    private static HelperLink Failed(string code, params string[] args) => new(null, new SessionError(code, args));
}
