using System.Buffers.Binary;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using SimpleDhcp.Core.Ntp;

namespace SimpleDhcp.Core.Tests.Ntp;

public class NtpResponderTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 25, 1, 2, 3, TimeSpan.Zero);

    internal static byte[] Request(int version = 4, int mode = 3, byte poll = 6, int length = 48, ulong transmit = 0x0123456789ABCDEF)
    {
        var data = new byte[Math.Max(length, 48)];
        data[0] = (byte)(version << 3 | mode);
        data[2] = poll;
        BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(40), transmit);
        return data[..length];
    }

    private static ulong U64(byte[] data, int at) => BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(at));
    private static uint U32(byte[] data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));

    /// <summary>era 0 기준의 NTP 시각을 되돌린다.</summary>
    private static DateTimeOffset FromNtp(ulong value, int era = 0)
    {
        var seconds = (long)(value >> 32) + ((long)era << 32);
        var ticks = (long)((value & 0xFFFFFFFF) * TimeSpan.TicksPerSecond >> 32);
        return new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(seconds * TimeSpan.TicksPerSecond + ticks);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void 버전_3과_4의_클라이언트_요청에_답한다(int version)
    {
        var time = new FakeTimeProvider(Start);
        var reply = NtpResponder.Respond(Request(version, poll: 9), Start, time)!;
        Assert.Equal(48, reply.Length);
        Assert.Equal(version << 3 | 4, reply[0]); // leap 0, 요청의 버전, 서버 모드
        Assert.Equal(10, reply[1]);
        Assert.Equal(9, reply[2]);
        Assert.InRange((sbyte)reply[3], -30, -6);
        Assert.Equal("LOCL", Encoding.ASCII.GetString(reply, 12, 4));
    }

    [Theory]
    [InlineData(0UL)]
    [InlineData(1UL)]
    [InlineData(0xFFFFFFFFFFFFFFFFUL)]
    [InlineData(0x83AA7E80DEADBEEFUL)]
    public void 요청의_송신_시각을_비트_그대로_originate에_넣는다(ulong transmit)
        => Assert.Equal(transmit, U64(NtpResponder.Respond(Request(transmit: transmit), Start, new FakeTimeProvider(Start))!, 24));

    [Fact]
    public void 받은_시각과_보내는_시각을_따로_넣는다()
    {
        var time = new FakeTimeProvider(Start);
        time.Advance(TimeSpan.FromMilliseconds(250));
        var reply = NtpResponder.Respond(Request(), Start, time)!;
        Assert.Equal(Start, FromNtp(U64(reply, 32)), TimeSpan.FromTicks(2));
        Assert.Equal(Start.AddMilliseconds(250), FromNtp(U64(reply, 40)), TimeSpan.FromTicks(2));
        // 옛 ntpd는 reference가 transmit보다 늦으면 버린다. 0이면 동기화되지 않은 것으로 본다
        Assert.InRange(U64(reply, 16), 1UL, U64(reply, 40));
    }

    [Fact]
    public void root_값은_클라이언트가_받아들이는_범위다()
    {
        var reply = NtpResponder.Respond(Request(), Start, new FakeTimeProvider(Start))!;
        var delay = U32(reply, 4) / 65536.0;
        var dispersion = U32(reply, 8) / 65536.0;
        // busybox ntpd가 가장 엄격하다(root distance 1초). timesyncd 5초, chrony 3초
        Assert.True(delay / 2 + dispersion < 0.5);
        Assert.True(dispersion > 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void 모드_3이_아니면_무시한다(int mode)
        => Assert.Null(NtpResponder.Respond(Request(mode: mode), Start, new FakeTimeProvider(Start)));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(7)]
    public void 다른_버전은_무시한다(int version)
        => Assert.Null(NtpResponder.Respond(Request(version), Start, new FakeTimeProvider(Start)));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(12)]
    [InlineData(47)]
    public void 짧은_패킷은_무시한다(int length)
        => Assert.Null(NtpResponder.Respond(Request(length: length), Start, new FakeTimeProvider(Start)));

    [Theory]
    [InlineData(48)]
    [InlineData(68)]
    [InlineData(1024)]
    public void 응답은_요청보다_길지_않다(int length)
        => Assert.Equal(48, NtpResponder.Respond(Request(length: length), Start, new FakeTimeProvider(Start))!.Length);

    [Fact]
    public void 무작위_입력에도_예외를_내지_않는다()
    {
        var random = new Random(1);
        var time = new FakeTimeProvider(Start);
        for (var i = 0; i < 10_000; i++)
        {
            var data = new byte[random.Next(0, 100)];
            random.NextBytes(data);
            var reply = NtpResponder.Respond(data, Start, time);
            if (reply is not null) Assert.True(reply.Length <= data.Length);
        }
    }

    [Theory]
    [InlineData("2036-02-07T06:28:15Z", 0xFFFFFFFFu, 0)]
    [InlineData("2036-02-07T06:28:17Z", 1u, 1)]
    [InlineData("2040-01-01T00:00:00Z", 123010304u, 1)]
    public void 시대_넘김_2036년(string text, uint seconds, int era)
    {
        var now = DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        var reply = NtpResponder.Respond(Request(), now, new FakeTimeProvider(now))!;
        Assert.Equal(seconds, U32(reply, 40));
        Assert.Equal(seconds, U32(reply, 32));
        Assert.Equal(now, FromNtp(U64(reply, 40), era), TimeSpan.FromTicks(2));
    }

    [Fact]
    public void 시대가_바뀌는_순간에도_0은_보내지_않는다()
    {
        var now = new DateTimeOffset(2036, 2, 7, 6, 28, 16, TimeSpan.Zero);
        var reply = NtpResponder.Respond(Request(), now, new FakeTimeProvider(now))!;
        Assert.NotEqual(0UL, U64(reply, 40)); // 0은 "모름"이다
        Assert.Equal(0u, U32(reply, 40));
    }
}
