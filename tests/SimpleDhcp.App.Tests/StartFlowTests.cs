using SimpleDhcp.Core;
using SimpleDhcp.Core.Storage;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.Tests;

public class StartFlowTests
{
    [Fact]
    public async Task Connected_network_is_started_only_after_confirmation()
    {
        var h = new Harness();
        h.Control.Reject(ErrorCodes.ConnectedNetwork, "true", "false");
        h.Answers.Enqueue(true);
        await h.StartAsync();

        Assert.Equal(2, h.Control.Starts.Count);
        Assert.False(h.Control.Starts[0].AllowConnectedNetwork);
        Assert.True(h.Control.Starts[1].AllowConnectedNetwork);
        Assert.False(h.Control.Starts[1].AllowUnverified);
        Assert.Single(h.Confirms);
        Assert.NotEmpty(h.Confirms[0].Risk);
        Assert.Equal(SessionState.Running, h.Vm.State);
        Assert.Empty(h.Vm.Messages);
    }

    [Fact]
    public async Task Cancelling_the_confirmation_does_not_retry()
    {
        var h = new Harness();
        h.Control.Reject(ErrorCodes.Unverified, "socket error");
        await h.StartAsync();

        Assert.Single(h.Control.Starts);
        Assert.Single(h.Confirms);
        Assert.Equal(SessionState.Stopped, h.Vm.State);
        Assert.True(h.Vm.CanStart);
    }

    [Fact]
    public async Task Both_confirmations_accumulate()
    {
        var h = new Harness();
        h.Control.Reject(ErrorCodes.ConnectedNetwork, "false", "true");
        h.Control.Reject(ErrorCodes.Unverified, "timeout");
        h.Answers.Enqueue(true);
        h.Answers.Enqueue(true);
        await h.StartAsync();

        Assert.Equal(3, h.Control.Starts.Count);
        Assert.True(h.Control.Starts[2].AllowConnectedNetwork);
        Assert.True(h.Control.Starts[2].AllowUnverified);
    }

    [Fact]
    public async Task Another_server_shows_its_address_and_offers_no_way_to_continue()
    {
        var h = new Harness();
        h.Control.Reject(ErrorCodes.OtherServer, "192.0.2.254");
        h.Answers.Enqueue(true);
        await h.StartAsync();

        Assert.Single(h.Control.Starts);
        Assert.Empty(h.Confirms);
        Assert.Contains("192.0.2.254", Assert.Single(h.Vm.Messages).Text);
    }

    [Fact]
    public async Task Adapter_and_address_are_locked_while_running()
    {
        var h = new Harness();
        await h.StartAsync();
        Assert.False(h.Vm.CanEditNetwork);
        Assert.False(h.Vm.CanStart);
        Assert.True(h.Vm.CanStop);
        await h.Vm.StopAsync();
        Assert.True(h.Vm.CanEditNetwork);
        Assert.Equal(1, h.Control.Stops);
    }

    [Fact]
    public async Task Wired_adapters_come_first_and_virtual_ones_last()
    {
        var h = new Harness();
        h.Adapters.List =
        [
            FakeAdapters.Make("v", "vEthernet", virt: true),
            FakeAdapters.Make("w", "Wi-Fi", wired: false),
            FakeAdapters.Make("down", "Ethernet 2", up: false),
            FakeAdapters.Make("e", "Ethernet"),
        ];
        await h.Vm.RefreshAdaptersAsync();
        Assert.Equal(["e", "down", "w", "v"], h.Vm.Adapters.Select(a => a.Id));
        Assert.Equal("e", h.Vm.SelectedAdapter?.Id);
    }

    [Fact]
    public async Task Static_adapter_address_is_used_and_locked_and_a_typed_one_returns_afterwards()
    {
        var h = new Harness();
        h.Adapters.List =
        [
            FakeAdapters.Make("e", "Ethernet"),
            FakeAdapters.Make("s", "Ethernet 2", origin: AddressOrigin.Static, address: "192.168.100.7", prefix: 25),
        ];
        await h.Vm.RefreshAdaptersAsync();
        // 다른 어댑터가 쓰는 대역은 피해서 제안한다
        Assert.Equal("192.168.101.1", h.Vm.AddressText);
        Assert.Equal("24", h.Vm.PrefixText);
        Assert.False(h.Vm.AddressLocked);
        h.Vm.AddressText = "192.0.2.1";

        h.Vm.SelectedAdapter = h.Vm.Adapters.Single(a => a.Id == "s");
        Assert.True(h.Vm.AddressLocked);
        Assert.Equal("192.168.100.7", h.Vm.AddressText);
        Assert.Equal("25", h.Vm.PrefixText);

        h.Vm.SelectedAdapter = h.Vm.Adapters.Single(a => a.Id == "e");
        Assert.Equal("192.0.2.1", h.Vm.AddressText);
    }

    [Fact]
    public async Task Invalid_address_is_reported_without_calling_the_server()
    {
        var h = new Harness();
        await h.Vm.RefreshAdaptersAsync();
        h.Vm.AddressText = "300.1.1.1";
        await h.Vm.StartAsync();
        Assert.Empty(h.Control.Starts);
        Assert.Single(h.Vm.Messages);
    }

    [Fact]
    public async Task Saved_pool_outside_the_subnet_falls_back_to_the_automatic_range()
    {
        var data = new AppData();
        data.Settings.PoolFirst = "198.51.100.10";
        data.Settings.PoolLast = "198.51.100.20";
        data.Reservations[Harness.MacA.ToString()] = "198.51.100.30";
        data.Reservations[Harness.MacB.ToString()] = "192.0.2.30";
        var h = new Harness(data);
        await h.Vm.RefreshAdaptersAsync();
        h.Vm.AddressText = "192.0.2.1";
        await h.Vm.StartAsync();

        var config = Assert.Single(h.Control.Starts).Config;
        Assert.Equal("192.0.2.100", config.PoolFirst.ToString());
        Assert.Equal("192.0.2.200", config.PoolLast.ToString());
        Assert.Equal([Harness.MacB], config.Reservations.Keys);
        Assert.Contains(h.Vm.Messages, m => m.Code == "app.pool-fallback");
        Assert.Contains(h.Vm.Messages, m => m.Code == "app.reservations-skipped");
    }

    [Fact]
    public async Task Saved_settings_and_leases_are_sent_with_the_start()
    {
        var data = new AppData();
        data.Settings.PoolFirst = "192.0.2.10";
        data.Settings.PoolLast = "192.0.2.20";
        data.Settings.LeaseMinutes = 5;
        data.Settings.SendGateway = true;
        data.Settings.Dns = ["192.0.2.53"];
        data.Leases.Add(new LeaseRecord { Mac = Harness.MacA.ToString(), Address = "192.0.2.11" });
        var h = new Harness(data);
        await h.Vm.RefreshAdaptersAsync();
        h.Vm.AddressText = "192.0.2.1";
        await h.Vm.StartAsync();

        var request = Assert.Single(h.Control.Starts);
        Assert.Equal("192.0.2.10", request.Config.PoolFirst.ToString());
        Assert.Equal(TimeSpan.FromMinutes(5), request.Config.LeaseTime);
        Assert.True(request.Config.SendGateway);
        Assert.Single(request.Config.DnsServers);
        Assert.Equal(Harness.MacA, Assert.Single(request.KnownLeases).Mac);
        Assert.Equal("eth", data.Settings.AdapterId);
        Assert.Equal("192.0.2.1", data.Settings.ServerAddress);
    }

    [Fact]
    public async Task Stop_pressed_during_checking_does_not_retry()
    {
        var h = new Harness();
        var gate = new TaskCompletionSource<bool>();
        h.Control.OnStart.Enqueue(_ => gate.Task);
        await h.Vm.RefreshAdaptersAsync();
        var start = h.Vm.StartAsync();
        await Harness.Until(() => h.Control.Starts.Count == 1);
        Assert.True(h.Vm.CanStop);
        Assert.False(h.Vm.CanStart);
        await h.Vm.StopAsync();
        h.Control.Fail(ErrorCodes.ConnectedNetwork, "true", "true");
        gate.SetResult(false);
        await start;
        Assert.Single(h.Control.Starts);
        Assert.Empty(h.Confirms);
    }

    [Fact]
    public async Task Leftover_restore_file_is_offered_and_restored_on_confirmation()
    {
        var h = new Harness(before: x => x.Restore.Exists = true);
        h.Answers.Enqueue(true);
        await h.Vm.CheckRestoreAsync();
        Assert.Single(h.Confirms);
        Assert.Equal(1, h.Control.Restores);
    }

    [Fact]
    public async Task Declined_restore_keeps_the_button()
    {
        var h = new Harness(before: x => x.Restore.Exists = true);
        await h.Vm.CheckRestoreAsync();
        Assert.Equal(0, h.Control.Restores);
        Assert.True(h.Vm.CanRestore);
    }

    [Fact]
    public async Task Damaged_restore_file_is_explained_and_not_deleted()
    {
        var h = new Harness(before: x =>
        {
            x.Restore.Exists = true;
            x.Restore.LoadError = new InvalidDataException("Invalid restore file: version");
        });
        await h.Vm.CheckRestoreAsync();
        var message = Assert.Single(h.Vm.Messages);
        Assert.Equal(ErrorCodes.RestoreFileInvalid, message.Code);
        Assert.Contains("restore.json", message.Text);
        Assert.Contains("version", message.Detail);
        Assert.Empty(h.Confirms);
        Assert.Equal(0, h.Restore.Deletes);
        Assert.Equal(0, h.Control.Restores);
    }
}
