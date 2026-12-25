using System.Threading.Channels;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform;

/// <summary>
/// 권한 쪽에서 연결 하나를 처리한다. 연결이 끊기거나 메시지가 잘못되거나 종료 신호를 받으면
/// 세션을 Dispose(중지와 복원)하고 끝난다. 중지 뒤에도 연결이 있으면 다음 명령을 기다린다.
/// </summary>
internal static class HelperConnection
{
    private const int MaxPending = 16;
    private static readonly TimeSpan FlushWait = TimeSpan.FromSeconds(2);

    public static async Task RunAsync(Stream stream, IServerControl session, CancellationToken shutdown)
    {
        var channel = new LineChannel(stream);
        var outbound = Channel.CreateUnbounded<IpcMessage>(new UnboundedChannelOptions { SingleReader = true });
        void Send(IpcMessage message) => outbound.Writer.TryWrite(message);

        session.StateChanged += s => Send(new StateMessage(s.ToString(), null, true));
        session.LeaseChanged += e => Send(new LeaseMessage(e.Kind.ToString(),
            e.Lease is null ? null : IpcConvert.ToDto(e.Lease), e.OtherServer?.ToString()));
        session.Notice += n => Send(new NoticeMessage(n.Code, [.. n.Args]));
        session.Error += e => Send(new ErrorMessage(e.Code, [.. e.Args]));
        session.Activity += a => Send(new ActivityMessage(a.Kind.ToString(), a.Mac.ToString()));

        using var broken = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var writer = Task.Run(async () =>
        {
            try
            {
                await foreach (var message in outbound.Reader.ReadAllAsync().ConfigureAwait(false))
                    await channel.WriteAsync(message, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // 화면이 사라졌다
                await broken.CancelAsync().ConfigureAwait(false);
            }
        });

        async Task ReplyAsync(int id, Func<Task<bool>> run)
        {
            var ok = false;
            try
            {
                ok = await run().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                System.Diagnostics.Trace.TraceError("Command failed: {0}", e);
                Send(new ErrorMessage(ErrorCodes.StartFailed, [e.GetType().Name]));
            }
            Send(new StateMessage(session.State.ToString(), id, ok));
        }

        var pending = new List<Task>();
        try
        {
            while (await channel.ReadAsync(broken.Token).ConfigureAwait(false) is { } message)
            {
                pending.RemoveAll(t => t.IsCompleted);
                if (pending.Count >= MaxPending) throw new IpcProtocolException("Too many commands");
                switch (message)
                {
                    case StartCommand start:
                        var request = IpcConvert.ToRequest(start);
                        pending.Add(ReplyAsync(start.Id, () => session.StartAsync(request)));
                        break;
                    case StopCommand stop:
                        pending.Add(ReplyAsync(stop.Id, async () => { await session.StopAsync().ConfigureAwait(false); return true; }));
                        break;
                    case SetReservationsCommand set:
                        var map = IpcConvert.ToMap(set.Reservations);
                        pending.Add(ReplyAsync(set.Id, () => session.SetReservationsAsync(map)));
                        break;
                    case RestoreCommand restore:
                        pending.Add(ReplyAsync(restore.Id, () => session.RestoreAsync()));
                        break;
                    default:
                        throw new IpcProtocolException("Unexpected message");
                }
            }
        }
        catch (IpcProtocolException e)
        {
            System.Diagnostics.Trace.TraceWarning("Protocol violation: {0}", e.Message);
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // 끊김 또는 종료 신호
        }

        // 종료 신호라면 아직 연결이 있으므로 되돌리는 과정도 화면에 전해진다
        await session.DisposeAsync().ConfigureAwait(false);
        await Task.WhenAll(pending).ConfigureAwait(false);
        outbound.Writer.TryComplete();
        await writer.WaitAsync(FlushWait).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await stream.DisposeAsync().ConfigureAwait(false);
    }
}
