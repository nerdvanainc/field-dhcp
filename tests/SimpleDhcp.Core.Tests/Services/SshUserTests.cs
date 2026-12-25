using SimpleDhcp.Core.Services;

namespace SimpleDhcp.Core.Tests.Services;

public sealed class SshUserTests
{
    [Theory]
    [InlineData("")]
    [InlineData("root")]
    [InlineData("pi_2")]
    [InlineData("john.doe")]
    [InlineData("svc-user")]
    public void 허용하는_이름(string user) => Assert.True(SshUser.IsValid(user));

    [Theory]
    [InlineData("-oProxyCommand=x")]
    [InlineData("-l")]
    [InlineData("a b")]
    [InlineData(" root")]
    [InlineData("a\"b")]
    [InlineData("a'b")]
    [InlineData("root;calc")]
    [InlineData("a&b")]
    [InlineData("a@b")]
    [InlineData("a\\b")]
    [InlineData("a\n")]
    [InlineData("{ip}")]
    [InlineData("사용자")]
    public void 거부하는_이름(string user) => Assert.False(SshUser.IsValid(user));

    [Fact]
    public void 길이는_64자까지()
    {
        Assert.True(SshUser.IsValid(new string('a', 64)));
        Assert.False(SshUser.IsValid(new string('a', 65)));
    }
}
