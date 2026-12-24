namespace SimpleDhcp.Platform.Tests;

public class SmokeTests
{
    // 작업 3에서 실제 시험으로 바꾼다
    [Fact]
    public void 시험_프로젝트가_실행된다() => Assert.NotNull(typeof(SimpleDhcp.Core.AdapterInfo).Assembly);
}
