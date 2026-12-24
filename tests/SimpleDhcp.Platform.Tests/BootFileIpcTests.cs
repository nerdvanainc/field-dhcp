using SimpleDhcp.Core;
using SimpleDhcp.Core.Dhcp;

namespace SimpleDhcp.Platform.Tests;

public class BootFileIpcTests
{
    private static SessionRequest Request(string? bootFile)
    {
        var request = Rig.Request();
        return request with { Config = request.Config with { BootFile = bootFile } };
    }

    [Theory]
    [InlineData(null)]
    [InlineData("boot/u-boot.bin")]
    public void 부팅_파일_이름을_전달한다(string? name)
    {
        var line = LineChannel.Serialize(IpcConvert.ToCommand(1, Request(name)));
        var command = (StartCommand)System.Text.Json.JsonSerializer.Deserialize(line, IpcContext.Default.IpcMessage)!;
        Assert.Equal(name, IpcConvert.ToRequest(command).Config.BootFile);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a\nb")]
    [InlineData("한글")]
    public void 권한_쪽_설정_검사가_잘못된_이름을_거른다(string name)
    {
        var command = IpcConvert.ToCommand(1, Request(null)) with { BootFile = name };
        Assert.Equal("boot-file", DhcpConfigRules.Validate(IpcConvert.ToRequest(command).Config));
    }

    [Fact]
    public void 지나치게_긴_이름은_메시지부터_거부한다()
    {
        var command = IpcConvert.ToCommand(1, Request(null)) with { BootFile = new string('a', 513) };
        Assert.Throws<IpcProtocolException>(() => IpcConvert.ToRequest(command));
    }
}
