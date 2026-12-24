using System.Net;
using System.Net.Sockets;

namespace SimpleDhcp.Core.Tests.Services;

/// <summary>127.0.0.1의 임시 포트에 여는 시험용 서버.</summary>
internal sealed class TestServer : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly List<Task<byte[]>> sessions = [];

    /// <param name="greeting">접속 직후 보낼 자료.</param>
    /// <param name="reply">첫 자료를 받은 뒤 보낼 자료.</param>
    public TestServer(byte[]? greeting = null, byte[]? reply = null)
    {
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = AcceptAsync(greeting, reply);
    }

    public int Port { get; }

    /// <summary>받은 접속마다 상대가 끊을 때까지 받은 바이트.</summary>
    public async Task<IReadOnlyList<byte[]>> SessionsAsync(int expected = 1)
    {
        var limit = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            Task<byte[]>[] now;
            lock (sessions) now = [.. sessions];
            if (now.Length >= expected) return await Task.WhenAll(now).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(DateTime.UtcNow < limit, "no connection");
            await Task.Delay(10);
        }
    }

    private async Task AcceptAsync(byte[]? greeting, byte[]? reply)
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(stop.Token);
                var session = ServeAsync(client, greeting, reply);
                lock (sessions) sessions.Add(session);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task<byte[]> ServeAsync(TcpClient client, byte[]? greeting, byte[]? reply)
    {
        using var owned = client;
        var received = new MemoryStream();
        try
        {
            var stream = client.GetStream();
            if (greeting is not null) await stream.WriteAsync(greeting, stop.Token);
            var buffer = new byte[1024];
            int n;
            while ((n = await stream.ReadAsync(buffer, stop.Token)) > 0)
            {
                if (received.Length == 0 && reply is not null) await stream.WriteAsync(reply, stop.Token);
                received.Write(buffer, 0, n);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { }
        return received.ToArray();
    }

    /// <summary>방금 닫아서 아무도 듣지 않는 포트.</summary>
    public static int ClosedPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
    }
}
