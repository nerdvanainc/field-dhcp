using System.Text;
using System.Threading.Channels;
using SimpleDhcp.Core.Dhcp;
using SimpleDhcp.Core.Tftp;

namespace SimpleDhcp.Platform.Tests;

public class TftpIpcTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 켤지_여부를_시작_명령으로_전달한다(bool tftp)
    {
        var request = Rig.Request();
        request = request with { Config = request.Config with { Tftp = tftp } };
        var line = Encoding.UTF8.GetString(LineChannel.Serialize(IpcConvert.ToCommand(1, request)));
        // 폴더와 받기 허용은 권한 프로세스에 보내지 않는다
        Assert.DoesNotContain("folder", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("write", line, StringComparison.OrdinalIgnoreCase);
        var command = (StartCommand)System.Text.Json.JsonSerializer.Deserialize(line, IpcContext.Default.IpcMessage)!;
        Assert.Equal(tftp, IpcConvert.ToRequest(command).Config.Tftp);
    }

    [Theory]
    [InlineData("192.168.100.100", 40000, 512, true)]
    [InlineData("192.168.100.100", 40000, 513, false)]
    [InlineData("192.168.100.100", 0, 4, false)]
    [InlineData("192.168.100.100", 65536, 4, false)]
    [InlineData("10.1", 40000, 4, false)]
    public void 받은_요청은_크기와_주소를_다시_검사한다(string address, int port, int length, bool ok)
    {
        var message = new TftpRequestMessage("a", address, port, new byte[length]);
        if (ok) Assert.Equal(port, IpcConvert.FromMessage(message).From.Port);
        else Assert.Throws<IpcProtocolException>(() => IpcConvert.FromMessage(message));
    }

    /// <summary>쓰기가 막힌 화면 쪽. 명령은 보내지 않는다.</summary>
    private sealed class Stuck : Stream
    {
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Hangup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly MemoryStream _written = new();
        public string Written { get { lock (_written) return Encoding.UTF8.GetString(_written.ToArray()); } }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default)
        {
            await Hangup.Task.WaitAsync(cancel);
            return 0;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancel = default)
        {
            await Release.Task;
            lock (_written) _written.Write(buffer.Span);
        }

        public override Task FlushAsync(CancellationToken cancel) => Task.CompletedTask;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Source : IServerControl
    {
        public event Action<string, StaticDevice>? StaticDeviceFound { add { } remove { } }
        public event Action<string, FindProgress>? FindProgressChanged { add { } remove { } }
        public Task<bool> FindStaticAsync(string adapterId, IReadOnlyList<string> subnets, CancellationToken cancel = default)
            => Task.FromResult(false);
        public Task CancelFindAsync(string adapterId, CancellationToken cancel = default) => Task.CompletedTask;
        public Task<bool> ConnectStaticAsync(string adapterId, IPAddress device, int prefix = 24, CancellationToken cancel = default)
            => Task.FromResult(false);
        public event Action<string, TftpDatagram>? TftpRequested;
        public event Action<string?, SessionNotice>? Notice;
        public event Action<string, SessionState>? StateChanged { add { } remove { } }
        public event Action<string, LeaseEvent>? LeaseChanged { add { } remove { } }
        public event Action<string, DhcpActivity>? Activity { add { } remove { } }
        public event Action<string, IPAddress>? TimeServed { add { } remove { } }
        public event Action<string?, SessionError>? Error { add { } remove { } }

        public void Request() => TftpRequested?.Invoke("a",
            new TftpDatagram(new TftpRequest(false, "f", TftpMode.Octet, new()).ToBytes(),
                new IPEndPoint(IPAddress.Parse("192.168.100.100"), 40000)));
        public void Tell() => Notice?.Invoke("a", new SessionNotice(NoticeCodes.LinkDown, []));

        public IReadOnlyDictionary<string, SessionState> States => new Dictionary<string, SessionState>();
        public SessionState GetState(string adapterId) => SessionState.Stopped;
        public Task<bool> StartAsync(SessionRequest request, CancellationToken cancel = default) => Task.FromResult(false);
        public Task StopAsync(string? adapterId = null, CancellationToken cancel = default) => Task.CompletedTask;
        public Task<bool> SetReservationsAsync(IReadOnlyDictionary<MacAddress, IPAddress> reservations,
            CancellationToken cancel = default) => Task.FromResult(true);
        public Task<bool> RestoreAsync(CancellationToken cancel = default) => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    [Fact]
    public async Task 화면이_밀려도_요청은_정해진_수만_쌓고_다른_알림은_버리지_않는다()
    {
        var stream = new Stuck();
        var source = new Source();
        var running = HelperConnection.RunAsync(stream, source, CancellationToken.None);
        for (var i = 0; i < 1000; i++) source.Request();
        source.Tell();
        stream.Release.SetResult();
        for (var i = 0; i < 500 && !stream.Written.Contains("link-down"); i++) await Task.Delay(10);
        Assert.Equal(HelperConnection.MaxQueuedRequests, Count(stream.Written, "\"tftpRequest\""));
        Assert.Contains("link-down", stream.Written);

        // 보낸 만큼 자리가 다시 난다
        source.Request();
        for (var i = 0; i < 500 && Count(stream.Written, "\"tftpRequest\"") == HelperConnection.MaxQueuedRequests; i++)
            await Task.Delay(10);
        Assert.Equal(HelperConnection.MaxQueuedRequests + 1, Count(stream.Written, "\"tftpRequest\""));
        stream.Hangup.SetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
