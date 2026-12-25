using System.Net.NetworkInformation;

namespace SimpleDhcp.Platform.Tests;

public class PcSubnetTests
{
    private static PcSubnet Net(string id, string address) => new(id, id, IPAddress.Parse(address), 24);

    [Fact]
    public void 어댑터_하나를_읽지_못하면_앞서_읽은_값을_쓰고_없으면_건너뛴다()
    {
        var broken = new HashSet<string> { "c" };
        var present = new List<string> { "a", "b", "c" };
        var reader = new PcSubnetReader(() => present.Select(id => (id, (Func<IEnumerable<PcSubnet>>)(() =>
            broken.Contains(id) ? throw new NetworkInformationException() : [Net(id, $"10.0.{id[0] - 'a'}.1")]))));

        Assert.Equal(["a", "b"], reader.Read().Select(s => s.AdapterId));
        broken.Add("a");
        Assert.Equal(["a", "b"], reader.Read().Select(s => s.AdapterId));
        // 없어진 어댑터의 값은 버린다
        present.Remove("a");
        Assert.Equal(["b"], reader.Read().Select(s => s.AdapterId));
        present.Add("a");
        Assert.Equal(["b"], reader.Read().Select(s => s.AdapterId));
    }

    [Fact]
    public void 목록을_읽지_못하면_예외다()
        => Assert.Throws<NetworkInformationException>(
            () => new PcSubnetReader(() => throw new NetworkInformationException()).Read());
}
