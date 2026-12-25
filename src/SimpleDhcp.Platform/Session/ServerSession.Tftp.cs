using System.Globalization;
using System.Net.Sockets;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Tftp;

namespace SimpleDhcp.Platform;

/// <summary>
/// 어댑터 하나의 TFTP 수신(설계 13장). 방화벽 → 69번 → 부팅 정보 순서로 켠다.
/// 파일은 다루지 않고 요청만 화면 프로세스에 넘긴다. 실패하면 TFTP만 끄고 DHCP와 시간 서버는 계속한다.
/// </summary>
internal sealed partial class ServerSession
{
    private const int TftpPort = 69;

    private sealed partial class Run
    {
        /// <summary>켜라고 했고 아직 포기하지 않았다.</summary>
        public bool TftpWanted;
        /// <summary>횟수 제한을 기억하므로 소켓을 다시 열어도 같은 것을 쓴다.</summary>
        public TftpRequestGate? TftpGate;
        public ITftpListener? TftpListener;
        public CancellationTokenSource? TftpCancel;
        public Task? TftpPump;
        public int TftpIndex;
        /// <summary>소켓을 다시 열어야 한다.</summary>
        public bool TftpStale;
        public bool TftpFirewallOpened;
    }

    /// <summary>반환값은 TFTP의 방화벽 안내다.</summary>
    private async Task<string?> StartTftpServerAsync(Run run, AdapterInfo adapter, CancellationToken token)
    {
        var server = run.Request.Config.ServerAddress;
        var prefix = run.Request.Config.PrefixLength;
        run.TftpWanted = true;
        // 일부만 추가되고 실패할 수 있어 부르기 전에 표시한다
        run.TftpFirewallOpened = true;
        string? guidance;
        try
        {
            guidance = await deps.Firewall.OpenTftpServerAsync(run.Adapter, server, prefix, token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            Fail(ErrorCodes.TftpFirewallFailed, ErrorText.Reason(e));
            await DropTftpServerAsync(run).ConfigureAwait(false);
            return null;
        }
        token.ThrowIfCancellationRequested();

        run.TftpGate = new TftpRequestGate(server, prefix, deps.Time);
        await OpenTftpListenerAsync(run, adapter).ConfigureAwait(false);
        return run.TftpWanted ? guidance : null;
    }

    /// <summary>열면 부팅 정보를 켠다. 주소를 아직 쓸 수 없으면 다음 확인 때 다시 하고, 그 밖의 실패는 포기한다.</summary>
    private async Task OpenTftpListenerAsync(Run run, AdapterInfo adapter)
    {
        try
        {
            var create = deps.CreateTftpListener ?? throw new NotSupportedException("No TFTP listener");
            run.TftpListener = create(adapter, run.Request.Config.ServerAddress);
            run.TftpIndex = adapter.Index;
            run.TftpStale = false;
            run.Engine!.SetBootFile(run.Request.Config.BootFile);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressNotAvailable)
        {
            run.TftpStale = true;
            run.Engine!.SetBootFile(null);
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            Fail(ErrorCodes.TftpPortInUse, DescribeOwner(TftpPort));
            await DropTftpServerAsync(run).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.TftpServerFailed, ErrorText.Reason(e));
            await DropTftpServerAsync(run).ConfigureAwait(false);
        }
    }

    /// <summary>TFTP만 끈다.</summary>
    private async Task DropTftpServerAsync(Run run)
    {
        run.TftpWanted = false;
        run.Engine?.SetBootFile(null);
        await CloseTftpListenerAsync(run).ConfigureAwait(false);
        if (run.TftpFirewallOpened && await CloseTftpFirewallAsync().ConfigureAwait(false)) run.TftpFirewallOpened = false;
    }

    private async Task<bool> CloseTftpFirewallAsync()
    {
        try
        {
            await deps.Firewall.CloseTftpServerAsync(AdapterId, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception e)
        {
            Fail(ErrorCodes.FirewallCloseFailed, ErrorText.Reason(e));
            return false;
        }
    }

    private void StartTftpPump(Run run)
    {
        if (run.TftpListener is not { } listener) return;
        var cancel = new CancellationTokenSource();
        run.TftpCancel = cancel;
        run.TftpPump = Task.Run(() => TftpPumpAsync(run, listener, cancel.Token));
    }

    private async Task TftpPumpAsync(Run run, ITftpListener listener, CancellationToken token)
    {
        await foreach (var request in listener.ReceiveAsync(token).ConfigureAwait(false))
            if (!run.Halted && run.TftpGate!.Accept(request.Data, request.From)) host.Raise(AdapterId, request);
    }

    /// <summary>주소, 링크, 인터페이스 번호가 바뀌었으면 다시 연다. 그 밖에 수신이 끝났으면 TFTP를 끈다.</summary>
    private async Task ReconcileTftpAsync(Run run, AdapterInfo adapter, CancellationToken token)
    {
        if (!run.TftpWanted) return;
        if (!run.TftpStale && run.TftpIndex == adapter.Index)
        {
            if (run.TftpPump is not { IsCompleted: true } ended) return;
            Fail(ErrorCodes.TftpServerFailed,
                ended.Exception is { } e ? ErrorText.Reason(e.InnerException!) : "Receive loop ended");
            await DropTftpServerAsync(run).ConfigureAwait(false);
            return;
        }
        await CloseTftpListenerAsync(run).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await OpenTftpListenerAsync(run, adapter).ConfigureAwait(false);
        StartTftpPump(run);
    }

    private static async Task CloseTftpListenerAsync(Run run)
    {
        var (cancel, pump, listener) = (run.TftpCancel, run.TftpPump, run.TftpListener);
        (run.TftpCancel, run.TftpPump, run.TftpListener) = (null, null, null);
        if (cancel is not null) await cancel.CancelAsync().ConfigureAwait(false);
        if (pump is not null) await pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        cancel?.Dispose();
        try
        {
            if (listener is not null) await listener.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceWarning("Cannot close the TFTP socket: {0}", e.Message);
        }
    }
}
