using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace SimpleDhcp.Platform.Tests;

public sealed class PortOwnerTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Windows_표_행_크기() => Assert.Equal(12, Marshal.SizeOf<MibUdpRowOwnerPid>());

    [Fact]
    public void Windows_표에서_포트의_PID를_찾는다()
    {
        var table = new byte[4 + 2 * 12];
        BinaryPrimitives.WriteUInt32LittleEndian(table, 2);
        void Row(int i, int port, uint pid)
        {
            var row = table.AsSpan(4 + i * 12);
            BinaryPrimitives.WriteUInt16BigEndian(row[4..], (ushort)port);
            BinaryPrimitives.WriteUInt32LittleEndian(row[8..], pid);
        }
        Row(0, 68, 10);
        Row(1, 67, 20);
        Assert.Equal("svc (PID 20)", new WindowsPortOwner(() => table, _ => "svc").Describe(67));
        Assert.Equal("unknown (PID 20)", new WindowsPortOwner(() => table, _ => null).Describe(67));
        Assert.Null(new WindowsPortOwner(() => table, _ => "svc").Describe(69));
        // 잘린 표는 넘어 읽지 않는다
        Assert.Null(new WindowsPortOwner(() => table.AsSpan(0, 20).ToArray(), _ => "svc").Describe(67));
    }

    [Fact]
    public void 실제_표에서_이_프로세스를_찾는다()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        Assert.EndsWith($"(PID {Environment.ProcessId})", PlatformServices.CreatePortOwner().Describe(port));
    }

    [Fact]
    public void proc에서_inode를_따라_프로세스를_찾는다()
    {
        Directory.CreateDirectory(_dir.File("net"));
        File.WriteAllText(_dir.File(Path.Combine("net", "udp")),
            "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode ref pointer drops\n"
            + "   1: 00000000:0044 00000000:0000 07 00000000:00000000 00:00000000 00000000     0        0 111 2 x 0\n"
            + "   2: 00000000:0043 00000000:0000 07 00000000:00000000 00:00000000 00000000     0        0 222 2 x 0\n");
        foreach (var pid in new[] { "30", "31", "self" })
        {
            Directory.CreateDirectory(_dir.File(Path.Combine(pid, "fd")));
            File.WriteAllText(_dir.File(Path.Combine(pid, "comm")), $"proc{pid}\n");
            File.WriteAllText(_dir.File(Path.Combine(pid, "fd", "3")), pid == "31" ? "socket:[222]" : "socket:[999]");
        }
        var owner = new LinuxPortOwner(_dir.Path, File.ReadAllText);
        Assert.Equal("proc31 (PID 31)", owner.Describe(67));
        Assert.Null(owner.Describe(69));
        // 프로세스를 알 수 없어도 사용 중인 것은 알린다
        Assert.Equal("unknown process", owner.Describe(68));
    }
}
