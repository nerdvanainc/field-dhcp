using System.Diagnostics;
using SimpleDhcp.Core.Arp;

namespace SimpleDhcp.Platform.Tests;

public class ArpProbeTests
{
    private static readonly MacAddress Found = new(0x020000000055);

    [Fact]
    public async Task 응답이_있으면_MAC을_돌려준다()
    {
        using var probe = new WindowsArpProbe(_ => Found, 4, TimeSpan.FromSeconds(2));
        Assert.Equal(Found, await probe.ProbeAsync(Sample.Server, default));
    }

    [Fact]
    public async Task 막혀도_제한_시간_안에_돌아오고_막힌_호출은_상한을_넘지_않는다()
    {
        using var release = new ManualResetEventSlim();
        var calls = 0;
        using var probe = new WindowsArpProbe(_ =>
        {
            Interlocked.Increment(ref calls);
            release.Wait();
            return null;
        }, 2, TimeSpan.FromMilliseconds(100));

        var watch = Stopwatch.StartNew();
        for (var i = 1; i <= 5; i++) Assert.Null(await probe.ProbeAsync(IPAddress.Parse($"192.0.2.{i}"), default));
        Assert.Null(await probe.ProbeAsync(IPAddress.Parse("192.0.2.1"), default));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
        Assert.Equal(2, Volatile.Read(ref calls));
        release.Set();
    }

    [Fact]
    public async Task 취소는_바로_돌아온다()
    {
        using var release = new ManualResetEventSlim();
        using var probe = new WindowsArpProbe(_ => { release.Wait(); return null; }, 2, TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.ProbeAsync(Sample.Server, cancel.Token));
        release.Set();
    }

    [Fact]
    public async Task 조회_오류는_응답_없음이다()
    {
        using var probe = new WindowsArpProbe(_ => throw new InvalidOperationException(), 2, TimeSpan.FromSeconds(2));
        Assert.Null(await probe.ProbeAsync(Sample.Server, default));
    }

    private static readonly MacAddress Own = new(0x020000000001);

    private static byte[] Arp(MacAddress mac, string sender) => ArpPacket.BuildRequest(mac, IPAddress.Parse(sender), Sample.Server);

    [Fact]
    public async Task Linux는_직접_보낸_ARP의_응답만_믿는다()
    {
        var target = IPAddress.Parse("192.168.100.50");
        var socket = new FakePacketSocket
        {
            // 다른 주소의 것과 PC 자신의 것은 응답이 아니다
            OnSend = _ => [Arp(Found, "192.168.100.51"), Arp(Own, "192.168.100.50"), [1, 2], Arp(Found, "192.168.100.50")],
        };
        using var probe = new LinuxArpProbe(() => socket, Own, Sample.Server, TimeSpan.FromMilliseconds(200));

        Assert.Equal(Found, await probe.ProbeAsync(target, default));

        Assert.True(ArpPacket.TryParse(socket.Sent[0], out var request));
        Assert.Equal((Sample.Server, target, Own), (request!.SenderIp, request.TargetIp, request.SenderMac));
        Assert.True(socket.Disposed);
    }

    [Fact]
    public async Task Linux에서_응답이_없으면_다시_묻고_null이다()
    {
        var socket = new FakePacketSocket();
        using var probe = new LinuxArpProbe(() => socket, Own, Sample.Server, TimeSpan.FromMilliseconds(100));
        Assert.Null(await probe.ProbeAsync(IPAddress.Parse("192.168.100.50"), default));
        Assert.Equal(2, socket.Sent.Count);
    }

    [Fact]
    public async Task Linux에서_소켓을_열지_못하면_null이다()
    {
        using var probe = new LinuxArpProbe(() => throw new IOException("no device"), Own, Sample.Server, TimeSpan.FromMilliseconds(100));
        Assert.Null(await probe.ProbeAsync(Sample.Server, default));
    }
}

/// <summary>보낼 때마다 받을 프레임을 정하는 패킷 소켓.</summary>
internal sealed class FakePacketSocket : IPacketSocket
{
    private readonly Queue<byte[]> _incoming = new();
    public Func<byte[], byte[][]> OnSend { get; set; } = _ => [];
    public List<byte[]> Sent { get; } = [];
    public bool Disposed { get; private set; }

    public void Send(byte[] frame)
    {
        Sent.Add(frame);
        foreach (var reply in OnSend(frame)) _incoming.Enqueue(reply);
    }

    public int Receive(byte[] buffer, int timeoutMs)
    {
        if (_incoming.TryDequeue(out var frame))
        {
            frame.CopyTo(buffer, 0);
            return frame.Length;
        }
        Thread.Sleep(Math.Min(timeoutMs, 5));
        return 0;
    }

    public void Dispose() => Disposed = true;
}
