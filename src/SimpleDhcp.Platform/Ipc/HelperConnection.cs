using System.Threading.Channels;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform;

/// <summary>
/// 권한 쪽에서 연결 하나를 처리한다. 연결이 끊기거나 메시지가 잘못되거나 종료 신호를 받으면
/// 서버를 Dispose(모든 어댑터의 중지와 복원)하고 끝난다. 중지 뒤에도 연결이 있으면 다음 명령을 기다린다.
/// </summary>
internal static class HelperConnection
{
    // 어댑터 16개의 시작과 중지가 한꺼번에 기다릴 수 있다
    private const int MaxPending = 64;
    /// <summary>
    /// 아직 화면에 쓰지 못한 TFTP 요청의 상한. 넘으면 버린다(장비가 다시 보낸다).
    /// 요청이 쌓여 중지 응답과 DHCP 알림이 늦어지지 않게 한다.
    /// </summary>
    internal const int MaxQueuedRequests = 32;
    private static readonly TimeSpan FlushWait = TimeSpan.FromSeconds(2);

    public static async Task RunAsync(Stream stream, IServerControl session, CancellationToken shutdown)
    {
        var channel = new LineChannel(stream);
        var outbound = Channel.CreateUnbounded<IpcMessage>(new UnboundedChannelOptions { SingleReader = true });
        void Send(IpcMessage message) => outbound.Writer.TryWrite(message);

        session.StateChanged += (id, s) => Send(new StateMessage(id, s.ToString()));
        session.LeaseChanged += (id, e) => Send(new LeaseMessage(id, e.Kind.ToString(),
            e.Lease is null ? null : IpcConvert.ToDto(e.Lease), e.OtherServer?.ToString()));
        session.Notice += (id, n) => Send(new NoticeMessage(n.Code, [.. n.Args], id));
        session.Error += (id, e) => Send(new ErrorMessage(e.Code, [.. e.Args], id));
        session.Activity += (id, a) => Send(new ActivityMessage(id, a.Kind.ToString(), a.Mac.ToString()));
        session.TimeServed += (id, a) => Send(new TimeServedMessage(id, a.ToString()));
        session.StaticDeviceFound += (id, d) => Send(new StaticDeviceMessage(id, d.Mac.ToString(), d.Address.ToString()));
        session.FindProgressChanged += (id, p) => Send(new FindProgressMessage(id, p.Index, p.Total, p.Subnet, p.Finished));
        var queued = 0;
        session.TftpRequested += (id, r) =>
        {
            if (Interlocked.Increment(ref queued) > MaxQueuedRequests) Interlocked.Decrement(ref queued);
            else Send(new TftpRequestMessage(id, r.From.Address.ToString(), r.From.Port, r.Data));
        };

        using var broken = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var writer = Task.Run(async () =>
        {
            try
            {
                await foreach (var message in outbound.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    await channel.WriteAsync(message, CancellationToken.None).ConfigureAwait(false);
                    if (message is TftpRequestMessage) Interlocked.Decrement(ref queued);
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // 화면이 사라졌다
                await broken.CancelAsync().ConfigureAwait(false);
            }
        });

        async Task ReplyAsync(int id, Func<Task<bool>> run, string? adapterId = null)
        {
            var ok = false;
            try
            {
                ok = await run().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                System.Diagnostics.Trace.TraceError("Command failed: {0}", e);
                Send(new ErrorMessage(ErrorCodes.StartFailed, [e.GetType().Name], adapterId));
            }
            Send(new ReplyMessage(id, ok));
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
                        pending.Add(ReplyAsync(start.Id, () => session.StartAsync(request), request.AdapterId));
                        break;
                    case StopCommand stop:
                        var target = IpcConvert.OptionalAdapterId(stop.AdapterId);
                        pending.Add(ReplyAsync(stop.Id,
                            async () => { await session.StopAsync(target).ConfigureAwait(false); return true; }, target));
                        break;
                    case SetReservationsCommand set:
                        var map = IpcConvert.ToMap(set.Reservations);
                        pending.Add(ReplyAsync(set.Id, () => session.SetReservationsAsync(map)));
                        break;
                    case RestoreCommand restore:
                        pending.Add(ReplyAsync(restore.Id, () => session.RestoreAsync()));
                        break;
                    // 오래 걸리는 명령도 기다리지 않아 중지 명령이 바로 처리된다
                    case FindStaticCommand find:
                        var findId = IpcConvert.AdapterId(find.AdapterId);
                        var subnets = IpcConvert.Subnets(find.Subnets);
                        pending.Add(ReplyAsync(find.Id, () => session.FindStaticAsync(findId, subnets), findId));
                        break;
                    case CancelFindCommand cancelFind:
                        var cancelId = IpcConvert.AdapterId(cancelFind.AdapterId);
                        pending.Add(ReplyAsync(cancelFind.Id,
                            async () => { await session.CancelFindAsync(cancelId).ConfigureAwait(false); return true; }, cancelId));
                        break;
                    case ConnectStaticCommand connect:
                        var connectId = IpcConvert.AdapterId(connect.AdapterId);
                        var device = IpcConvert.Address(connect.Address);
                        var prefix = IpcConvert.Prefix(connect.PrefixLength);
                        pending.Add(ReplyAsync(connect.Id, () => session.ConnectStaticAsync(connectId, device, prefix), connectId));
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
