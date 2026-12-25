namespace SimpleDhcp.Platform.Tests;

public class LinuxAddressTests
{
    private const string Ip = "/usr/sbin/ip", Nmcli = "/usr/bin/nmcli", Profile = "simple-dhcp-temp-eth0";

    /// <summary>ip와 nmcli의 상태를 흉내 낸다.</summary>
    private sealed class FakeLinux
    {
        public FakeRunner Runner { get; } = new();
        public List<(string Address, string? Label)> Addresses { get; } = [];
        public string DeviceState = "connected";
        public bool ProfileExists, ProfileActive, UpFails, NmRunning = true;
        public string? Active = Sample.Uuid;
        public string Device = "eth0";
        public string Configured = "";
        /// <summary>connection up uuid의 종료 코드. 3(시간 초과)은 활성화가 뒤에서 이어진다.</summary>
        public int UpExit;
        public bool StaysActivating = true, DeleteKeepsProfile;
        private const string TempUuid = "99999999-8888-7777-6666-555555555555";

        public FakeLinux() => Runner.Respond = Respond;

        private CommandResult Respond(string file, IReadOnlyList<string> args)
        {
            var line = string.Join(' ', args);
            var ok = new CommandResult(0, "", "");
            if (file == Ip)
            {
                if (line.StartsWith("-4 -o addr show"))
                    return ok with { Output = string.Concat(Addresses.Select(a => $"2: {Device}    inet {a.Address} scope global {a.Label ?? Device}\\       valid_lft forever\n")) };
                if (line.StartsWith("addr add")) Addresses.Add((args[2], args.Count > 6 ? args[6] : null));
                if (line.StartsWith("addr del")) Addresses.RemoveAll(a => a.Address == args[2]);
                return ok;
            }
            if (!NmRunning) return new(8, "", "NetworkManager is not running");
            if (line.StartsWith("-t -f ipv4.addresses connection show uuid"))
                return ok with { Output = $"ipv4.addresses:{Configured}\n" };
            if (line.EndsWith("device status")) return ok with { Output = $"{Device}:{DeviceState}\nlo:unmanaged\n" };
            if (line.EndsWith("connection show --active"))
                return ok with { Output = ProfileActive ? $"{TempUuid}:{Device}\n" : Active is null ? "" : $"{Active}:{Device}\n" };
            if (line.EndsWith("NAME,UUID connection show"))
                return ok with { Output = (ProfileExists ? $"simple-dhcp-temp-{Device}:{TempUuid}\n" : "") + $"Wired\\: one:{Sample.Uuid}\n" };
            if (line.Contains("connection add"))
            {
                ProfileExists = true;
                return ok;
            }
            if (line.Contains("connection delete"))
            {
                if (ProfileActive) { Addresses.RemoveAll(a => a.Label is null); Active = null; }
                ProfileActive = false;
                ProfileExists = DeleteKeepsProfile;
                return ok;
            }
            if (line.Contains("connection up id"))
            {
                if (UpFails) return new(4, "", "activation failed");
                ProfileActive = true;
                var add = Runner.Calls.Last(c => c.Contains("connection add")).Split(' ');
                Addresses.Add((add[Array.IndexOf(add, "ipv4.addresses") + 1], null));
                return ok;
            }
            if (line.Contains("connection up uuid"))
            {
                if (UpExit != 0)
                {
                    if (UpExit == 3 && StaysActivating) Active = args[^1];
                    DeviceState = UpExit == 3 ? "connecting (getting IP configuration)" : "disconnected";
                    return new(UpExit, "", "failed");
                }
                if (UpFails) return new(4, "", "activation failed");
                Active = args[^1];
                return ok;
            }
            return ok;
        }

        public LinuxAddressConfigurator Create(bool nmcli = true) => new(Runner, Ip, nmcli ? Nmcli : null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Sample.Uuid)]
    public async Task 임시_IP만_든_항목의_복원은_사용자의_주소와_연결을_건드리지_않는다(string? active)
    {
        var linux = new FakeLinux { Active = active };
        linux.Addresses.Add(("192.0.2.5/24", null));
        var configurator = linux.Create();
        var saved = await configurator.CaptureAsync(Eth, default);
        await configurator.AddTemporaryAsync(Eth, IPAddress.Parse("10.0.0.250"), 24, default);
        linux.Runner.Calls.Clear();

        // 강제 종료 뒤의 새 프로세스. 서버가 항목에서 원래 연결을 뺀 상태다
        await linux.Create().RestoreAsync(saved with
        {
            PreviousConnection = null, Addresses = [new AddedAddress(IPAddress.Parse("10.0.0.250"), 24)],
        }, default);

        Assert.Equal("192.0.2.5/24", Assert.Single(linux.Addresses).Address);
        Assert.DoesNotContain(linux.Runner.Calls, c => c.Contains(" up ") || c.Contains("connection delete"));
    }

    private static AdapterInfo Eth => Sample.Adapter("eth0");

    [Fact]
    public async Task NetworkManager가_관리하면_원래_UUID를_기억한다()
    {
        var saved = await new FakeLinux().Create().CaptureAsync(Eth, default);
        Assert.Equal((AddressMethod.NetworkManager, Sample.Uuid, 0), (saved.Method, saved.PreviousConnection, saved.Addresses.Count));
    }

    [Theory]
    [InlineData("unmanaged", true, true)]
    [InlineData("connected", false, true)]
    [InlineData("connected", true, false)]
    public async Task 관리하지_않으면_ip_명령이다(string state, bool running, bool nmcli)
    {
        var linux = new FakeLinux { DeviceState = state, NmRunning = running };
        var saved = await linux.Create(nmcli).CaptureAsync(Eth, default);
        Assert.Equal((AddressMethod.IpCommand, (string?)null), (saved.Method, saved.PreviousConnection));
    }

    [Theory]
    [InlineData("-eth0")]
    [InlineData("eth0 x")]
    [InlineData("../eth0")]
    [InlineData("abcdefghijklmnop")]
    public async Task 이상한_장치_이름은_거부한다(string name)
    {
        var linux = new FakeLinux();
        await Assert.ThrowsAsync<ArgumentException>(() => linux.Create().CaptureAsync(Sample.Adapter(name), default));
        Assert.Empty(linux.Runner.Calls);
    }

    [Fact]
    public async Task 임시_프로필은_저장하지_않고_만든다()
    {
        var linux = new FakeLinux();
        var configurator = linux.Create();
        await configurator.CaptureAsync(Eth, default);
        await configurator.ApplyAsync(Eth, Sample.Server, 24, default);
        var add = Assert.Single(linux.Runner.Calls, c => c.Contains("connection add"));
        Assert.Equal($"{Nmcli} connection add save no type ethernet con-name {Profile} ifname eth0 "
            + "connection.autoconnect no ipv4.method manual ipv4.addresses 192.168.100.1/24 ipv4.never-default yes ipv6.method link-local", add);
        Assert.Contains($"{Nmcli} --wait 10 connection up id {Profile}", linux.Runner.Calls);
    }

    [Fact]
    public async Task 프로필을_켜지_못하면_지우고_실패한다()
    {
        var linux = new FakeLinux { UpFails = true };
        await Assert.ThrowsAsync<CommandFailedException>(() => linux.Create().ApplyAsync(Eth, Sample.Server, 24, default));
        Assert.False(linux.ProfileExists);
    }

    [Fact]
    public async Task 링크가_없으면_바꾸기_전에_실패한다()
    {
        var linux = new FakeLinux { DeviceState = "unavailable" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => linux.Create().ApplyAsync(Eth, Sample.Server, 24, default));
        Assert.DoesNotContain(linux.Runner.Calls, c => c.Contains("connection add"));
    }

    [Fact]
    public async Task 프로필_복원은_지우고_원래_연결을_켠다_두_번_불러도_된다()
    {
        var linux = new FakeLinux();
        var configurator = linux.Create();
        await configurator.ApplyAsync(Eth, Sample.Server, 24, default);
        var saved = Sample.Saved(AddressMethod.NetworkManager, "eth0", Sample.Uuid, "192.168.100.1");
        await configurator.RestoreAsync(saved, default);
        Assert.False(linux.ProfileExists);
        Assert.Equal(Sample.Uuid, linux.Active);

        linux.Runner.Calls.Clear();
        await configurator.RestoreAsync(saved, default);
        Assert.DoesNotContain(linux.Runner.Calls, c => c.Contains("delete") || c.Contains(" up ") || c.Contains("addr del"));
    }

    [Fact]
    public async Task 되돌린_뒤의_원래_주소는_같은_값이어도_지우지_않는다()
    {
        var linux = new FakeLinux();
        linux.Addresses.Add(("192.168.100.1/24", null));
        await linux.Create().RestoreAsync(Sample.Saved(AddressMethod.NetworkManager, "eth0", Sample.Uuid, "192.168.100.1"), default);
        Assert.Single(linux.Addresses);
    }

    [Fact]
    public async Task 원래_연결을_켜지_못해도_링크가_없으면_성공이다()
    {
        var linux = new FakeLinux { ProfileExists = true, UpFails = true, DeviceState = "unavailable", Active = null };
        await linux.Create().RestoreAsync(Sample.Saved(AddressMethod.NetworkManager, "eth0", Sample.Uuid, "192.168.100.1"), default);
    }

    private static SavedAddress Leftover => Sample.Saved(AddressMethod.NetworkManager, "eth0", Sample.Uuid, "192.168.100.1");

    [Theory]
    [InlineData(3, true)]  // DHCP 서버가 없어 시간 초과, 활성화는 이어진다
    [InlineData(3, false)]
    [InlineData(4, false)] // 활성화 실패
    public async Task 임시_주소와_프로필이_없으면_원래_연결을_켜지_못해도_되돌리기는_끝난다(int exit, bool activating)
    {
        var linux = new FakeLinux { Active = null, UpExit = exit, StaysActivating = activating };
        var configurator = linux.Create();
        await configurator.ApplyAsync(Eth, Sample.Server, 24, default);
        await configurator.RestoreAsync(Leftover, default);
        Assert.False(linux.ProfileExists);
        // NetworkManager가 포기한 뒤 다시 불러도 성공해 다음 시작을 막지 않는다
        linux.Active = null;
        await configurator.RestoreAsync(Leftover, default);
    }

    [Fact]
    public async Task 임시_프로필이_남으면_실패다()
    {
        var linux = new FakeLinux { ProfileExists = true, Active = null, UpExit = 4, DeleteKeepsProfile = true };
        await Assert.ThrowsAsync<CommandFailedException>(() => linux.Create().RestoreAsync(Leftover, default));
    }

    [Fact]
    public async Task 임시_주소가_남으면_실패다()
    {
        var linux = new FakeLinux { ProfileExists = true, Active = null, UpExit = 4 };
        linux.Addresses.Add(("192.168.100.1/24", "eth0:s"));
        var respond = linux.Runner.Respond;
        // 지웠는데도 남아 있는 것처럼 한다
        linux.Runner.Respond = (file, args) => file == Ip && args[0] == "addr" && args[1] == "del"
            ? new CommandResult(0, "", "") : respond(file, args);
        await Assert.ThrowsAsync<CommandFailedException>(() => linux.Create().RestoreAsync(Leftover, default));
    }

    [Theory]
    [InlineData("connection show")]
    [InlineData("addr show")]
    public async Task 확인하지_못하면_실패다(string broken)
    {
        var linux = new FakeLinux { ProfileExists = true, Active = null, UpExit = 4 };
        var respond = linux.Runner.Respond;
        var upTried = false;
        linux.Runner.Respond = (file, args) =>
        {
            var line = string.Join(' ', args);
            upTried |= line.Contains("connection up uuid");
            return upTried && !line.Contains("connection up") && line.Contains(broken)
                ? new CommandResult(1, "", "broken") : respond(file, args);
        };
        await Assert.ThrowsAsync<CommandFailedException>(() => linux.Create().RestoreAsync(Leftover, default));
    }

    [Fact]
    public async Task ip_추가는_표시를_붙이고_복원은_표시한_것만_지운다()
    {
        var linux = new FakeLinux();
        var configurator = linux.Create(false);
        await configurator.ApplyAsync(Eth, Sample.Server, 24, default);
        Assert.Contains($"{Ip} addr add 192.168.100.1/24 dev eth0 label eth0:s", linux.Runner.Calls);
        linux.Addresses.Add(("192.0.2.9/24", null));
        var saved = Sample.Saved(AddressMethod.IpCommand, "eth0", null, "192.168.100.1", "192.0.2.9");
        await configurator.RestoreAsync(saved, default);
        await configurator.RestoreAsync(saved, default);
        Assert.Equal([("192.0.2.9/24", (string?)null)], linux.Addresses);
    }

    [Fact]
    public async Task 이름이_길면_표시_없이_정확히_같은_주소만_지운다()
    {
        var linux = new FakeLinux { Device = "enx020000000001" };
        var configurator = linux.Create(false);
        await configurator.ApplyAsync(Sample.Adapter(linux.Device), Sample.Server, 24, default);
        Assert.DoesNotContain(linux.Runner.Calls, c => c.Contains("label"));
        await configurator.RestoreAsync(Sample.Saved(AddressMethod.IpCommand, linux.Device, null, "192.168.100.1"), default);
        Assert.Empty(linux.Addresses);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("10.0.0.1/8, 192.168.100.1/24", 1)]
    public async Task 이름이_긴_장치의_임시_주소는_원래_연결에_없는_것만_지운다(string configured, int remaining)
    {
        var linux = new FakeLinux { Device = "enx020000000001", Configured = configured };
        linux.Addresses.Add(("192.168.100.1/24", null));
        await linux.Create().RestoreAsync(Sample.Saved(AddressMethod.NetworkManager, linux.Device, Sample.Uuid, "192.168.100.1"), default);
        Assert.Equal(remaining, linux.Addresses.Count);
    }

    [Fact]
    public async Task 이미_있는_주소는_추가하지_않고_지우지도_않는다()
    {
        var linux = new FakeLinux();
        linux.Addresses.Add(("192.168.100.1/24", null));
        var configurator = linux.Create(false);
        await Assert.ThrowsAsync<AddressAlreadyPresentException>(() => configurator.AddTemporaryAsync(Eth, Sample.Server, 24, default));
        await configurator.RemoveTemporaryAsync(Eth, Sample.Server, default);
        Assert.Single(linux.Addresses);
    }

    [Fact]
    public async Task 임시_주소를_추가하고_지운다()
    {
        var linux = new FakeLinux();
        var configurator = linux.Create();
        await configurator.AddTemporaryAsync(Eth, Sample.Server, 24, default);
        await configurator.RemoveTemporaryAsync(Eth, Sample.Server, default);
        Assert.Empty(linux.Addresses);
    }

    [Fact]
    public async Task Windows_방식의_기록은_거부한다()
        => await Assert.ThrowsAsync<InvalidOperationException>(() => new FakeLinux().Create()
            .RestoreAsync(Sample.Saved(AddressMethod.WindowsTemporary, Sample.WinId), default));
}
