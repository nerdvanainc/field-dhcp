namespace SimpleDhcp.Platform.Tests;

public sealed class ElevationTests
{
    private static readonly string[] Args = ["--helper", "--pipe", "name", "--parent", "1"];

    [Fact]
    public void Windows는_runas로_창_없이_띄운다()
    {
        var info = ElevatedProcess.CreateStartInfo(true, HelperLaunchMethod.Elevate, @"C:\app\app.exe", null, Args, _ => null);
        Assert.Equal((@"C:\app\app.exe", "runas", true), (info.FileName, info.Verb, info.UseShellExecute));
        Assert.Equal(System.Diagnostics.ProcessWindowStyle.Hidden, info.WindowStyle);
        Assert.Equal(Args, info.ArgumentList);
    }

    [Theory]
    [InlineData(HelperLaunchMethod.Elevate, "/usr/bin/pkexec")]
    [InlineData(HelperLaunchMethod.Sudo, "/usr/bin/sudo")]
    public void Linux는_pkexec나_sudo로_띄운다(HelperLaunchMethod method, string tool)
    {
        var info = ElevatedProcess.CreateStartInfo(false, method, "/opt/app", null, Args, name => "/usr/bin/" + name);
        Assert.Equal((tool, false), (info.FileName, info.UseShellExecute));
        Assert.Equal(["/opt/app", .. Args], info.ArgumentList);
    }

    [Fact]
    public void dotnet으로_실행_중이면_dll_경로를_함께_넘긴다()
    {
        var info = ElevatedProcess.CreateStartInfo(false, HelperLaunchMethod.Elevate, "/usr/share/dotnet/dotnet", "/opt/tool.dll", Args, n => "/usr/bin/" + n);
        Assert.Equal(["/usr/share/dotnet/dotnet", "/opt/tool.dll", .. Args], info.ArgumentList);
    }

    [Fact]
    public void pkexec가_없으면_구분되는_오류다()
    {
        var error = Assert.Throws<ElevationException>(
            () => ElevatedProcess.CreateStartInfo(false, HelperLaunchMethod.Elevate, "/opt/app", null, Args, _ => null));
        Assert.Equal(ErrorCodes.PkexecMissing, error.Code);
    }

    [Theory]
    [InlineData(true, 126, true)]
    [InlineData(true, 127, true)]
    [InlineData(true, 1, false)]
    [InlineData(false, 126, false)]
    public void pkexec의_126과_127은_취소다(bool pkexec, int code, bool cancelled)
        => Assert.Equal(cancelled, ElevatedProcess.IsCancellation(pkexec, code));

    [Theory]
    [InlineData("--helper")]
    [InlineData("--helper --pipe a")]
    [InlineData("--helper --pipe a --parent x")]
    [InlineData("--helper --pipe a --parent 1 --extra 1")]
    [InlineData("--helper --pipe a --parent 1 --uid 1000")]
    [InlineData("--pipe a --parent 1")]
    public async Task 잘못된_인자는_접속하지_않고_끝낸다(string line)
        => Assert.Equal(2, await HelperHost.RunAsync(line.Split(' '), new HelperOptions(), _ => null,
            () => throw new InvalidOperationException(), null, CancellationToken.None));

    [Fact]
    public void 권한_쪽이_기대하는_uid()
    {
        Assert.Equal(1000u, HelperHost.ExpectedUid("1000", null, false));
        Assert.Equal(1000u, HelperHost.ExpectedUid("1000", 5, true)); // pkexec의 값이 먼저다
        Assert.Null(HelperHost.ExpectedUid(null, 5, false));
        Assert.Null(HelperHost.ExpectedUid("x", null, true));
        Assert.Equal(5u, HelperHost.ExpectedUid(null, 5, true));
    }
}
