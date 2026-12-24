using System.Text;
using SimpleDhcp.Core.Services;

namespace SimpleDhcp.Core.Tests.Services;

public class BannerClassifierTests
{
    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);
    private static ServiceInfo Banner(int port, byte[] banner) => BannerClassifier.Classify(port, banner, default);
    private static ServiceInfo Http(int port, string reply) => BannerClassifier.Classify(port, default, B(reply));

    [Fact]
    public void SSH_머리말()
        => Assert.Equal(new ServiceInfo(12345, ServiceKind.Ssh, true, "SSH-2.0-dropbear_2022.83"),
            Banner(12345, B("SSH-2.0-dropbear_2022.83\r\n")));

    [Fact]
    public void FTP_인사말()
        => Assert.Equal(new ServiceInfo(21, ServiceKind.Ftp, true, "220 Test FTP ready"), Banner(21, B("220 Test FTP ready\r\n")));

    [Fact]
    public void SMTP_인사말은_FTP로_보지_않는다()
    {
        var info = Banner(25, B("220 host.example ESMTP ready\r\n"));
        Assert.Equal(ServiceKind.Unknown, info.Kind);
        Assert.False(info.Confirmed);
    }

    [Fact]
    public void TELNET_협상은_어느_포트에서든_확인한다()
    {
        var info = Banner(12345, [0xFF, 0xFD, 0x18, 0xFF, 0xFB, 0x01, (byte)'l', (byte)'o', (byte)'g', (byte)'i', (byte)'n', (byte)':', (byte)' ']);
        Assert.Equal(new ServiceInfo(12345, ServiceKind.Telnet, true, "login:"), info);
    }

    [Fact]
    public void TELNET_협상만_있으면_Detail은_없다()
        => Assert.Equal(new ServiceInfo(23, ServiceKind.Telnet, true, null),
            Banner(23, [0xFF, 0xFA, 0x18, 0x01, 0xFF, 0xF0, 0xFF, 0xFD, 0x1F]));

    [Theory]
    [InlineData(23)]
    [InlineData(2323)]
    public void TELNET_포트의_글자_응답(int port)
        => Assert.Equal(new ServiceInfo(port, ServiceKind.Telnet, true, "device login:"), Banner(port, B("\r\ndevice login: ")));

    [Fact]
    public void TELNET_포트가_HEAD에_글자로_답해도_TELNET이다()
        => Assert.Equal(ServiceKind.Telnet, Http(23, "Password: ").Kind);

    [Fact]
    public void 다른_포트의_글자_응답은_추정만_한다()
    {
        var info = Banner(8000, B("hello\r\n"));
        Assert.Equal(new ServiceInfo(8000, ServiceKind.Http, false, "hello"), info);
    }

    [Fact]
    public void VNC_머리말()
        => Assert.Equal(new ServiceInfo(5901, ServiceKind.Vnc, true, "RFB 003.008"), Banner(5901, B("RFB 003.008\n")));

    [Fact]
    public void HTTP_응답은_Server_머리글을_남긴다()
        => Assert.Equal(new ServiceInfo(12345, ServiceKind.Http, true, "lighttpd/1.4"),
            Http(12345, "HTTP/1.0 200 OK\r\nContent-Type: text/html\r\nserver: lighttpd/1.4\r\n\r\n"));

    [Fact]
    public void Server_머리글이_없으면_상태_줄을_남긴다()
        => Assert.Equal(new ServiceInfo(80, ServiceKind.Http, true, "HTTP/1.1 404 Not Found"),
            Http(80, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n"));

    [Fact]
    public void RTSP_응답()
        => Assert.Equal(ServiceKind.Rtsp, Http(554, "RTSP/1.0 400 Bad Request\r\n\r\n").Kind);

    [Theory]
    [InlineData(102, ServiceKind.S7)]
    [InlineData(502, ServiceKind.Modbus)]
    [InlineData(4840, ServiceKind.OpcUa)]
    [InlineData(9100, ServiceKind.Printer)]
    [InlineData(44818, ServiceKind.EtherNetIp)]
    [InlineData(443, ServiceKind.Https)]
    [InlineData(8443, ServiceKind.Https)]
    public void 접속만_하는_포트는_항상_추정이다(int port, ServiceKind kind)
        => Assert.Equal(new ServiceInfo(port, kind, false, null), BannerClassifier.Classify(port, B("SSH-2.0-x\r\n"), default));

    [Fact]
    public void 응답이_없으면_포트로_추정한다()
    {
        Assert.Equal(new ServiceInfo(22, ServiceKind.Ssh, false, null), BannerClassifier.Classify(22, default, default));
        Assert.Equal(new ServiceInfo(12345, ServiceKind.Unknown, false, null), BannerClassifier.Classify(12345, default, default));
    }

    [Fact]
    public void Detail은_제어_문자를_지우고_80자로_자른다()
    {
        var info = Banner(21, B("220 \u001b[31m\u0000a\u0007b\u202Ec\u200B" + new string('x', 200)));
        Assert.Equal(80, info.Detail!.Length);
        Assert.StartsWith("220 [31mabcxxx", info.Detail);
    }

    [Fact]
    public void Detail은_첫_줄만_남긴다()
        => Assert.Equal("220-first", Banner(21, B("220-first\r\n220 second\r\n")).Detail);

    [Fact]
    public void 글자가_아닌_응답은_Detail이_없다()
    {
        var info = Banner(23, [0x00, 0x01, 0x02, 0x80, 0x81]);
        Assert.Equal(new ServiceInfo(23, ServiceKind.Telnet, false, null), info);
    }

    [Fact]
    public void 무작위_바이트에서_예외가_없다()
    {
        var random = new Random(1);
        for (var i = 0; i < 5000; i++)
        {
            var data = new byte[random.Next(0, 64)];
            random.NextBytes(data);
            if (data.Length > 1 && i % 2 == 0) { data[0] = 0xFF; data[1] = (byte)random.Next(0xF0, 0x100); }
            var info = BannerClassifier.Classify(23, data, data);
            Assert.True(info.Detail is null || info.Detail.Length <= 80);
        }
    }
}
