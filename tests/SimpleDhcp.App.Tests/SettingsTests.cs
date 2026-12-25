using SimpleDhcp.App.ViewModels;
using SimpleDhcp.Core.Storage;
using static SimpleDhcp.App.Tests.Harness;

namespace SimpleDhcp.App.Tests;

public class SettingsTests
{
    private static async Task<Harness> Ready(AppData? data = null)
    {
        var h = new Harness(data);
        await h.Vm.RefreshAdaptersAsync();
        h.Vm.AddressText = "192.0.2.1";
        return h;
    }

    [Fact]
    public async Task Bad_fields_are_pointed_out_and_nothing_is_saved()
    {
        var h = await Ready();
        var s = new SettingsViewModel(h.Vm)
        {
            PoolFirst = "198.51.100.1", PoolLast = "198.51.100.9", LeaseMinutes = "0", Dns = "1.2.3",
            Ports = "70000", Concurrency = "999",
        };
        s.AddReservation();
        s.Reservations[0].Mac = "zz";
        s.Reservations[0].Address = "192.0.2.5";
        Assert.False(s.Save());
        Assert.NotEmpty(s.PoolError);
        Assert.NotEmpty(s.LeaseError);
        Assert.NotEmpty(s.DnsError);
        Assert.NotEmpty(s.PortsError);
        Assert.NotEmpty(s.ConcurrencyError);
        Assert.NotEmpty(s.ReservationError);
        Assert.Equal("", h.Data.Settings.PoolFirst);
        Assert.Equal(60, h.Data.Settings.LeaseMinutes);
    }

    [Theory]
    [InlineData("192.0.2.10", "", false)]
    [InlineData("192.0.2.20", "192.0.2.10", false)]
    [InlineData("192.0.2.1", "192.0.2.10", false)]
    [InlineData("192.0.2.10", "192.0.2.20", true)]
    [InlineData("", "", true)]
    public async Task Pool_is_checked_against_the_server_subnet(string first, string last, bool ok)
    {
        var h = await Ready();
        var s = new SettingsViewModel(h.Vm) { PoolFirst = first, PoolLast = last };
        Assert.Equal(ok, s.Save());
    }

    [Theory]
    [InlineData("192.0.2.1")]
    [InlineData("198.51.100.5")]
    [InlineData("192.0.2.5")] // 두 장비에 같은 IP
    public async Task Bad_reservations_are_refused(string second)
    {
        var h = await Ready();
        var s = new SettingsViewModel(h.Vm);
        s.AddReservation();
        s.Reservations[0].Mac = MacA.ToString();
        s.Reservations[0].Address = "192.0.2.5";
        s.AddReservation();
        s.Reservations[1].Mac = MacB.ToString();
        s.Reservations[1].Address = second;
        Assert.False(s.Save());
        Assert.NotEmpty(s.ReservationError);
    }

    [Fact]
    public async Task Untouched_values_from_another_subnet_do_not_block_saving()
    {
        var data = new AppData();
        data.Settings.PoolFirst = "198.51.100.10";
        data.Settings.PoolLast = "198.51.100.20";
        data.Reservations[MacA.ToString()] = "198.51.100.30";
        var h = await Ready(data);
        var s = new SettingsViewModel(h.Vm) { LeaseMinutes = "10" };
        Assert.True(s.Save());
        Assert.Equal(10, h.Data.Settings.LeaseMinutes);
    }

    [Fact]
    public async Task While_running_reservations_apply_now_and_the_rest_next_start()
    {
        var h = await Ready();
        await h.Vm.StartAsync();
        var s = new SettingsViewModel(h.Vm);
        s.AddReservation();
        s.Reservations[0].Mac = "7c-df-a1-00-00-01";
        s.Reservations[0].Address = "192.0.2.5";
        Assert.True(s.Save());
        Assert.False(s.NeedsRestart);
        // 전달은 화면 스레드 밖에서 한다
        await Harness.Until(() => h.Control.Reservations.Count > 0);
        Assert.Equal("192.0.2.5", h.Control.Reservations[^1][MacA].ToString());
        Assert.Equal("192.0.2.5", h.Data.Reservations[MacA.ToString()]);

        s.LeaseMinutes = "30";
        Assert.True(s.Save());
        Assert.True(s.NeedsRestart);
        Assert.NotEmpty(s.StatusText);
    }

    [Fact]
    public async Task Language_and_sound_take_effect_at_once()
    {
        var h = await Ready();
        var s = new SettingsViewModel(h.Vm) { LanguageIndex = 1, NotifySound = false };
        Assert.True(s.Save());
        Assert.Equal("ko", h.Data.Settings.Language);
        Assert.Equal("ko", h.Vm.Language);
        Assert.False(h.Data.Settings.NotifySound);
        s.TestSound(); // 들어 보기는 끈 상태에서도 낸다
        Assert.Equal(1, h.Sound.Played);
    }
}

public class AboutTests
{
    [Fact]
    public async Task Website_opens_only_when_asked()
    {
        var h = new Harness();
        var s = new SettingsViewModel(h.Vm);
        Assert.Empty(h.Opened);
        Assert.Matches(@"^Simple DHCP \d+\.\d+\.\d+$", s.ProductText);
        Assert.Equal("Made by Nerdvana Inc.", s.MadeByText);
        await s.OpenWebsiteAsync();
        Assert.Equal("https://nerdvana.co.kr/", Assert.Single(h.Opened).AbsoluteUri);
        Assert.Empty(h.Copied);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_browser_that_does_not_open_copies_the_address_and_says_so(bool throws)
    {
        var h = new Harness(language: "ko");
        h.Vm.OpenUri = _ => throws ? throw new InvalidOperationException("no browser") : Task.FromResult(false);
        var s = new SettingsViewModel(h.Vm);
        await s.OpenWebsiteAsync();
        Assert.Equal("https://nerdvana.co.kr", Assert.Single(h.Copied));
        Assert.Contains("https://nerdvana.co.kr", s.StatusText);
        Assert.Equal("제작: 너드바나 (Nerdvana Inc.)", s.MadeByText);
    }
}
