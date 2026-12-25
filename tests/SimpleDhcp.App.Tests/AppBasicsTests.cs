using Microsoft.Extensions.Time.Testing;
using SimpleDhcp.App.Services;
using SimpleDhcp.Core.Storage;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.Tests;

public class AppBasicsTests
{
    [Theory]
    [InlineData(new string[0], true)]
    [InlineData(new[] { "--demo" }, true)]
    [InlineData(new[] { "--demo", "--lang", "ko", "--screenshot", "x" }, true)]
    [InlineData(new[] { "--quit" }, true)]
    [InlineData(new[] { "--screenshot", "x" }, false)]
    [InlineData(new[] { "--lang", "ko" }, false)]
    [InlineData(new[] { "--demo", "--lang", "fr" }, false)]
    [InlineData(new[] { "--unknown" }, false)]
    public void Options(string[] args, bool ok) => Assert.Equal(ok, AppOptions.TryParse(args, out _));

    [Fact]
    public void Data_folder_is_per_user_and_differs_from_the_restore_folder()
    {
        Assert.Equal(Path.Combine("base", "SimpleDhcp"), AppPaths.Resolve(null, "base"));
        Assert.Equal("elsewhere", AppPaths.Resolve("elsewhere", "base"));
        Assert.NotEqual(Path.GetDirectoryName(PlatformServices.DefaultRestorePath), AppPaths.DataDirectory);
    }

    [Fact]
    public async Task Saves_are_delayed_and_use_a_snapshot()
    {
        var time = new FakeTimeProvider();
        var data = new AppData();
        var saved = new List<AppData>();
        var saver = new DataSaver(data.Clone, d => { saved.Add(d); return true; }, _ => { }, time, a => a());
        saver.MarkDirty();
        saver.MarkDirty();
        Assert.Empty(saved);
        time.Advance(TimeSpan.FromSeconds(1));
        data.Aliases["x"] = "y";
        await saver.Pending;
        Assert.Empty(Assert.Single(saved).Aliases);
        Assert.True(saver.Flush());
        Assert.Equal(2, saved.Count);
    }

    [Fact]
    public void Demo_data_uses_only_documentation_addresses()
    {
        var data = Demo.DemoData.Create(DateTimeOffset.UnixEpoch, "en");
        Assert.All(data.Leases, l => Assert.StartsWith("192.0.2.", l.Address));
        Assert.StartsWith("192.0.2.", data.Settings.ServerAddress);
    }

    [Fact]
    public async Task Demo_runs_without_touching_the_system()
    {
        var data = Demo.DemoData.Create(DateTimeOffset.UtcNow, "en");
        var control = new Demo.DemoControl(TimeProvider.System, TimeSpan.Zero, _ => Task.CompletedTask);
        var vm = new ViewModels.MainViewModel(data, new ViewModels.MainDependencies(control, new Demo.DemoAdapters(),
            new Demo.DemoRestore(), new Demo.DemoScan(TimeSpan.Zero), Core.Vendors.VendorDatabase.LoadEmbedded(),
            TimeProvider.System, a => a()), System.Globalization.CultureInfo.InvariantCulture);
        await vm.RefreshAdaptersAsync();
        Assert.Equal("192.0.2.1", vm.AddressText);
        await vm.StartAsync();
        await Harness.Until(() => vm.State == SessionState.Running && vm.Cards.Count >= 3);
        Assert.Empty(vm.Messages);
        await control.DisposeAsync();
        vm.Dispose();
    }
}
