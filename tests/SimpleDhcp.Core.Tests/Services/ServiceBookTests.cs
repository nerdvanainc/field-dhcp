using SimpleDhcp.Core.Services;
using SimpleDhcp.Core.Storage;

namespace SimpleDhcp.Core.Tests.Services;

public class ServiceBookTests
{
    private static readonly int[] Auto = [22, 80];
    private static ServiceInfo Ssh => new(22, ServiceKind.Ssh, true, "SSH-2.0");
    private static ServiceInfo Http => new(80, ServiceKind.Http, true, null);
    private static ServiceInfo Other => new(12345, ServiceKind.Unknown, false, null);

    private static int[] Ports(ServiceBook book) => book.Services.Select(s => s.Port).ToArray();

    [Fact]
    public void One_empty_auto_scan_keeps_services_and_a_second_removes_them()
    {
        var book = new ServiceBook();
        book.ApplyAuto(Auto, [Http, Ssh]);
        Assert.Equal([22, 80], Ports(book));

        book.ApplyAuto(Auto, []);
        Assert.Equal([22, 80], Ports(book));
        book.ApplyAuto(Auto, []);
        Assert.Empty(book.Services);
    }

    [Fact]
    public void A_service_seen_again_starts_counting_from_zero()
    {
        var book = new ServiceBook();
        book.ApplyAuto(Auto, [Ssh, Http]);
        book.ApplyAuto(Auto, [Ssh]);
        book.ApplyAuto(Auto, [Ssh, Http]);
        book.ApplyAuto(Auto, [Ssh]);
        Assert.Equal([22, 80], Ports(book));
        book.ApplyAuto(Auto, [Ssh]);
        Assert.Equal([22], Ports(book));
    }

    [Fact]
    public void Ports_outside_the_scanned_list_are_never_removed_by_auto_scans()
    {
        var book = new ServiceBook();
        book.Add(Other);
        book.ApplyAuto(Auto, [Ssh]);
        book.ApplyAuto(Auto, []);
        book.ApplyAuto(Auto, []);
        Assert.Equal([12345], Ports(book));
    }

    [Fact]
    public void A_user_scan_replaces_at_once()
    {
        var book = new ServiceBook();
        book.ApplyAuto(Auto, [Ssh, Http]);
        book.ApplyUser(Auto, [Http]);
        Assert.Equal([80], Ports(book));
    }

    [Fact]
    public void Newer_result_replaces_the_same_port_and_clear_empties()
    {
        var book = new ServiceBook();
        book.Add(new ServiceInfo(80, ServiceKind.Http, false, null));
        book.Add(Http);
        Assert.True(Assert.Single(book.Services).Confirmed);
        book.Clear();
        Assert.Empty(book.Services);
    }

    [Fact]
    public void Notify_sound_is_on_by_default_and_clone_is_independent()
    {
        var data = new AppData();
        Assert.True(data.Settings.NotifySound);
        data.Aliases["a"] = "b";
        data.Leases.Add(new LeaseRecord { Mac = "m" });
        var copy = data.Clone();
        data.Aliases["a"] = "c";
        data.Leases[0].Mac = "x";
        data.Settings.Dns.Add("192.0.2.1");
        Assert.Equal("b", copy.Aliases["a"]);
        Assert.Equal("m", copy.Leases[0].Mac);
        Assert.Empty(copy.Settings.Dns);
    }
}
