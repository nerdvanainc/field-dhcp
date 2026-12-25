using System.Buffers.Binary;

namespace SimpleDhcp.Core.Ntp;

/// <summary>
/// NTP v3, v4 클라이언트 요청(모드 3)에 대한 48바이트 응답(설계 14장). PC 시각(UTC)을 그대로 알려 주며
/// PC 시계는 바꾸지 않는다. 어떤 입력에도 예외를 내지 않는다.
/// </summary>
public static class NtpResponder
{
    public const int PacketLength = 48;
    private const int ClientMode = 3, ServerMode = 4;
    private const byte Stratum = 10;
    /// <summary>2^-20초(약 1us).</summary>
    private const sbyte Precision = -20;
    /// <summary>16.16 고정 소수점의 약 10ms. 가장 엄격한 busybox ntpd의 한계(1초)보다 훨씬 작다.</summary>
    private const uint RootDispersion = 655;
    private static readonly long EraStart = new DateTime(1900, 1, 1).Ticks;

    /// <summary>답할 요청이 아니면 null. 응답은 요청보다 길지 않다.</summary>
    /// <param name="received">요청을 받은 시각.</param>
    /// <param name="time">보내는 시각을 여기서 읽는다.</param>
    public static byte[]? Respond(ReadOnlySpan<byte> request, DateTimeOffset received, TimeProvider time)
    {
        if (request.Length < PacketLength) return null;
        var version = (request[0] >> 3) & 7;
        if ((request[0] & 7) != ClientMode || version is not (3 or 4)) return null;

        var reply = new byte[PacketLength];
        reply[0] = (byte)(version << 3 | ServerMode); // leap 0
        reply[1] = Stratum;
        reply[2] = request[2]; // poll
        reply[3] = unchecked((byte)Precision);
        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(8), RootDispersion); // root delay는 0
        "LOCL"u8.CopyTo(reply.AsSpan(12));
        var receivedStamp = Timestamp(received);
        // reference: 기준이 PC 시계 자신이므로 지금 맞춘 것으로 본다
        BinaryPrimitives.WriteUInt64BigEndian(reply.AsSpan(16), receivedStamp);
        // originate: 클라이언트는 자기가 보낸 값과 비트 그대로 같은지 확인한다
        request.Slice(40, 8).CopyTo(reply.AsSpan(24));
        BinaryPrimitives.WriteUInt64BigEndian(reply.AsSpan(32), receivedStamp);
        BinaryPrimitives.WriteUInt64BigEndian(reply.AsSpan(40), Timestamp(time.GetUtcNow()));
        return reply;
    }

    /// <summary>
    /// 1900년부터의 초(32비트)와 소수부(32비트). 초는 2036-02-07에 0으로 넘어가며(era 1),
    /// 클라이언트가 자기 시각에 가까운 시대로 해석한다.
    /// </summary>
    private static ulong Timestamp(DateTimeOffset at)
    {
        var ticks = at.UtcTicks - EraStart;
        var seconds = unchecked((uint)(ticks / TimeSpan.TicksPerSecond));
        var fraction = (uint)(((ulong)(ticks % TimeSpan.TicksPerSecond) << 32) / TimeSpan.TicksPerSecond);
        var stamp = (ulong)seconds << 32 | fraction;
        // 0은 "모름"이라는 뜻이다
        return stamp == 0 ? 1 : stamp;
    }
}
