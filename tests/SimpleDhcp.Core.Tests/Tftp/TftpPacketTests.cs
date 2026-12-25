using System.Text;
using SimpleDhcp.Core.Tftp;

namespace SimpleDhcp.Core.Tests.Tftp;

public class TftpPacketTests
{
    private static byte[] Raw(int opcode, string body) => [0, (byte)opcode, .. Encoding.ASCII.GetBytes(body)];

    private static T Parse<T>(byte[] data) where T : TftpPacket
    {
        Assert.True(TftpPacket.TryParse(data, out var packet));
        return Assert.IsType<T>(packet);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void 요청을_해석한다(int opcode, bool write)
    {
        var r = Parse<TftpRequest>(Raw(opcode, "boot/fw.bin\0octet\0"));
        Assert.Equal(write, r.IsWrite);
        Assert.Equal("boot/fw.bin", r.FileName);
        Assert.Equal(TftpMode.Octet, r.Mode);
        Assert.Equal(new TftpOptions(), r.Options);
    }

    [Theory]
    [InlineData("OCTET", TftpMode.Octet)]
    [InlineData("NetASCII", TftpMode.NetAscii)]
    [InlineData("mail", TftpMode.Unsupported)]
    [InlineData("", TftpMode.Unsupported)]
    public void 전송_방식(string mode, TftpMode expected)
        => Assert.Equal(expected, Parse<TftpRequest>(Raw(1, $"a\0{mode}\0")).Mode);

    [Fact]
    public void 옵션_이름은_대소문자를_가리지_않고_모르는_것은_버린다()
    {
        var r = Parse<TftpRequest>(Raw(1, "a\0octet\0BlkSize\0512\0windowsize\04\0TSIZE\00\0Timeout\03\0"));
        Assert.Equal(new TftpOptions(512, 0, 3), r.Options);
    }

    [Theory]
    [InlineData("blksize", "7", null)]
    [InlineData("blksize", "8", 8)]
    [InlineData("blksize", "1428", 1428)]
    [InlineData("blksize", "65464", 1428)]
    [InlineData("blksize", "99999999999999999999", null)]
    [InlineData("blksize", "-1", null)]
    [InlineData("blksize", " 512", null)]
    [InlineData("blksize", "", null)]
    public void 블록_크기를_제한한다(string name, string value, int? expected)
        => Assert.Equal(expected, Parse<TftpRequest>(Raw(1, $"a\0octet\0{name}\0{value}\0")).Options.BlockSize);

    [Theory]
    [InlineData("0", null)]
    [InlineData("1", 1)]
    [InlineData("255", 255)]
    [InlineData("256", null)]
    public void 대기_시간의_범위(string value, int? expected)
        => Assert.Equal(expected, Parse<TftpRequest>(Raw(1, $"a\0octet\0timeout\0{value}\0")).Options.Timeout);

    [Fact]
    public void 같은_옵션은_처음_것을_쓰고_끝이_잘린_옵션은_버린다()
    {
        var r = Parse<TftpRequest>(Raw(1, "a\0octet\0blksize\0100\0blksize\0200\0tsize\05"));
        Assert.Equal(new TftpOptions(100), r.Options);
    }

    [Fact]
    public void 자료와_확인과_오류와_OACK를_해석한다()
    {
        var d = Parse<TftpData>([0, 3, 1, 2, 9, 8]);
        Assert.Equal(0x0102, d.Block);
        Assert.Equal(new byte[] { 9, 8 }, d.Payload.ToArray());
        Assert.Equal(new TftpAck(0xFFFF), Parse<TftpAck>([0, 4, 0xFF, 0xFF]));
        Assert.Equal(new TftpError(1, "nope"), Parse<TftpError>([0, 5, 0, 1, .. "nope\0"u8]));
        Assert.Equal(new TftpError(8, "x"), Parse<TftpError>([0, 5, 0, 8, (byte)'x']));
        Assert.Equal(new TftpOptions(1428, 10, 2), Parse<TftpOptionAck>(Raw(6, "blksize\01428\0tsize\010\0timeout\02\0")).Options);
    }

    [Fact]
    public void 생성한_것을_다시_해석하면_같다()
    {
        var request = new TftpRequest(true, "x.cfg", TftpMode.NetAscii, new TftpOptions(1024, 5, 9));
        Assert.Equal(request, Parse<TftpRequest>(request.ToBytes()));
        Assert.Equal(new byte[] { 0, 3, 0, 7, 1, 2 }, new TftpData(7, new byte[] { 1, 2 }).ToBytes());
        Assert.Equal(new byte[] { 0, 4, 1, 0 }, new TftpAck(256).ToBytes());
        Assert.Equal(new byte[] { 0, 5, 0, 2, (byte)'n', (byte)'o', 0 }, new TftpError(2, "no").ToBytes());
        Assert.Equal(Raw(6, "blksize\0512\0"), new TftpOptionAck(new TftpOptions(512)).ToBytes());
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0 })]
    [InlineData(new byte[] { 0, 1 })]
    [InlineData(new byte[] { 0, 1, (byte)'a' })]
    [InlineData(new byte[] { 0, 1, (byte)'a', 0, (byte)'o' })]
    [InlineData(new byte[] { 0, 3, 0 })]
    [InlineData(new byte[] { 0, 4 })]
    [InlineData(new byte[] { 0, 5, 0 })]
    [InlineData(new byte[] { 0, 9, 0, 0 })]
    [InlineData(new byte[] { 1, 1, 0, 0 })]
    public void 깨진_입력은_거부한다(byte[] data) => Assert.False(TftpPacket.TryParse(data, out _));

    [Fact]
    public void 임의의_입력에도_예외를_내지_않는다()
    {
        var random = new Random(1);
        for (var i = 0; i < 20000; i++)
        {
            var data = new byte[random.Next(0, 80)];
            random.NextBytes(data);
            if (data.Length > 1) (data[0], data[1]) = (0, (byte)random.Next(0, 8));
            // 구분자가 자주 나오게 해서 문자열 해석까지 들어가게 한다
            for (var j = 2; j < data.Length; j++)
                if (random.Next(4) == 0) data[j] = 0;
            TftpPacket.TryParse(data, out _);
        }
    }
}
