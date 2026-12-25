using System.Net;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SimpleDhcp.App.Services;
using SimpleDhcp.App.ViewModels;
using SimpleDhcp.App.Views;
using SimpleDhcp.Core.Storage;
using SimpleDhcp.Core.Tftp;
using SimpleDhcp.Platform;
using static SimpleDhcp.App.Tests.Harness;

namespace SimpleDhcp.App.Tests;

/// <summary>TFTP 서버의 설정과 화면(설계 13장).</summary>
public sealed class TftpUiTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("sdhcp-app-tftp-");
    public void Dispose() => _folder.Delete(true);

    private async Task<Harness> Ready(bool tftp = true, string language = "en", Action<AppSettings>? change = null)
    {
        var h = new Harness(language: language, before: h =>
        {
            h.Data.Settings.Tftp = tftp;
            h.Data.Settings.TftpFolder = _folder.FullName;
            change?.Invoke(h.Data.Settings);
        });
        await h.Vm.RefreshAdaptersAsync();
        return h;
    }

    private async Task<Harness> Running(string language = "en")
    {
        var h = await Ready(language: language);
        await h.Vm.StartAsync();
        return h;
    }

    private static TftpUpdate Update(long id, string name = "fw.bin", TftpTransferState state = TftpTransferState.Progress,
        bool write = false, long bytes = 1_048_576, long? total = 2_097_152, string? error = null,
        string ip = "192.168.100.100")
        => new("eth", 1, new TftpTransferEvent(id, state, new IPEndPoint(IPAddress.Parse(ip), 40000), write, name, bytes, total,
            TimeSpan.FromSeconds(2), error, []));

    private static void Show(Harness h, params TftpUpdate[] updates)
    {
        foreach (var u in updates) h.Vm.OnTransfer(u);
        h.Advance(0.25);
    }

    // ---- 설정 ----

    [Fact]
    public async Task The_settings_are_off_by_default_and_saved()
    {
        var h = new Harness();
        await h.Vm.RefreshAdaptersAsync();
        var s = new SettingsViewModel(h.Vm);
        Assert.Equal((false, "", false, ""), (s.Tftp, s.TftpFolder, s.TftpAllowWrite, s.BootFile));
        (s.Tftp, s.TftpFolder, s.TftpAllowWrite, s.BootFile) = (true, $"  {_folder.FullName}  ", true, " pxelinux.0 ");
        Assert.True(s.Save());
        var saved = h.Data.Settings;
        Assert.Equal((true, _folder.FullName, true, "pxelinux.0"), (saved.Tftp, saved.TftpFolder, saved.TftpAllowWrite, saved.BootFile));
    }

    [Theory]
    [InlineData("", "folder")]
    [InlineData("tftp", "full path")]
    [InlineData("\\\\server\\share", "Network")]
    public async Task An_unusable_folder_is_not_saved_and_says_why(string folder, string reason)
    {
        var h = await Ready(tftp: false);
        var s = new SettingsViewModel(h.Vm);
        (s.Tftp, s.TftpFolder) = (true, folder);
        Assert.False(s.Save());
        Assert.Contains(reason, s.TftpFolderError);
        Assert.False(h.Data.Settings.Tftp);
    }

    [Fact]
    public async Task A_missing_folder_is_not_created_and_is_accepted_only_while_off()
    {
        var h = await Ready(tftp: false);
        var missing = Path.Combine(_folder.FullName, "none");
        var s = new SettingsViewModel(h.Vm);
        (s.Tftp, s.TftpFolder) = (true, missing);
        Assert.False(s.Save());
        Assert.False(Directory.Exists(missing));
        s.Tftp = false;
        Assert.True(s.Save());
        Assert.Equal("", s.TftpFolderError);
    }

    [Fact]
    public async Task The_boot_file_name_is_checked_and_needs_tftp()
    {
        var h = await Ready(tftp: false);
        var s = new SettingsViewModel(h.Vm);
        s.BootFile = "부팅.bin";
        Assert.False(s.Save());
        Assert.NotEmpty(s.BootFileError);
        s.BootFile = "boot.bin";
        Assert.True(s.BootNeedsTftp);
        s.Tftp = true;
        Assert.False(s.BootNeedsTftp);
        Assert.True(s.Save());
        Assert.Equal("", s.BootFileError);
    }

    [Fact]
    public async Task Changes_apply_from_the_next_start()
    {
        var h = await Running();
        var s = new SettingsViewModel(h.Vm);
        s.TftpAllowWrite = true;
        Assert.True(s.Save());
        Assert.True(s.NeedsRestart);
        Assert.Contains("TFTP", s.StatusText);
    }

    // ---- 시작 ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_server_gets_the_switch_and_the_boot_file_only_with_tftp(bool tftp)
    {
        var h = await Ready(tftp, change: s => s.BootFile = "pxelinux.0");
        await h.Vm.StartAsync();
        var config = h.Control.Starts[^1].Config;
        Assert.Equal(tftp, config.Tftp);
        Assert.Equal(tftp ? "pxelinux.0" : null, config.BootFile);
        Assert.Equal(tftp, h.Vm.ShowTransfers);
        await h.Vm.StopAsync();
        Assert.False(h.Vm.ShowTransfers);
    }

    [Fact]
    public async Task An_empty_boot_file_name_is_null()
    {
        var h = await Running();
        Assert.Null(h.Control.Starts[^1].Config.BootFile);
    }

    [Theory]
    [InlineData("ko", "폴더")]
    [InlineData("en", "folder")]
    public async Task A_vanished_folder_keeps_dhcp_running_without_tftp(string language, string word)
    {
        var h = await Ready(language: language, change: s => s.BootFile = "a");
        h.Data.Settings.TftpFolder = Path.Combine(_folder.FullName, "gone");
        await h.Vm.StartAsync();
        var config = h.Control.Starts[^1].Config;
        Assert.False(config.Tftp);
        Assert.Null(config.BootFile);
        var row = h.Vm.Adapters.Single();
        Assert.True(row.IsRunning);
        Assert.Contains(word, row.ErrorText);
        Assert.False(row.CanRetry);
        Assert.False(h.Vm.ShowTransfers);
        await h.Vm.StopAsync();
        Assert.False(row.IsFailed);
    }

    [Theory]
    [InlineData(ErrorCodes.TftpPortInUse)]
    [InlineData(ErrorCodes.TftpFirewallFailed)]
    [InlineData(ErrorCodes.TftpServerFailed)]
    public async Task A_tftp_failure_shows_on_the_running_row(string code)
    {
        var posted = new Queue<Action>();
        var direct = true;
        var h = new Harness(before: h =>
        {
            h.Data.Settings.Tftp = true;
            h.Data.Settings.TftpFolder = _folder.FullName;
        }, post: a => { if (direct) a(); else posted.Enqueue(a); });
        await h.Vm.RefreshAdaptersAsync();
        h.Control.OnStart.Enqueue(request =>
        {
            h.Control.FailOn(request.AdapterId, code, "other.exe (PID 5)");
            h.Control.Set(request.AdapterId, SessionState.Running);
            return Task.FromResult(true);
        });
        await h.Vm.StartAsync();
        var row = h.Vm.Adapters.Single();
        Assert.True(row.IsRunning);
        Assert.True(row.HasError);
        Assert.False(row.CanRetry);
        Assert.Contains("TFTP", row.ErrorText);
        Assert.False(h.Vm.ShowTransfers);

        await h.Vm.StopAsync();
        Assert.False(row.IsFailed);
        Assert.Equal("", row.StatusText);
    }

    // ---- 최근 전송 ----

    [Fact]
    public async Task The_list_is_hidden_until_tftp_is_on_or_something_was_sent()
    {
        var h = await Ready(tftp: false);
        await h.Vm.StartAsync();
        Assert.False(h.Vm.ShowTransfers);
        await h.Vm.StopAsync();

        h.Data.Settings.Tftp = true;
        await h.Vm.StartAsync();
        Assert.True(h.Vm.ShowTransfers);
        Assert.False(h.Vm.HasTransfers);
        Show(h, Update(1));
        await h.Vm.StopAsync();
        // 기록이 있으면 멈춘 뒤에도 보인다. 저장하지는 않는다
        Assert.True(h.Vm.ShowTransfers);
        Assert.False(new Harness(h.Data.Clone()).Vm.ShowTransfers);
    }

    [Fact]
    public async Task A_row_shows_device_file_direction_progress_speed_and_result()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100", "plc");
        Show(h, Update(1));
        var row = Assert.Single(h.Vm.Transfers);
        Assert.Equal("plc (192.168.100.100)", row.Device);
        Assert.Equal("fw.bin", row.File);
        Assert.Equal("PC → device", row.Direction);
        Assert.Equal(50, row.Percent);
        Assert.Contains("50%", row.ProgressText);
        Assert.Equal("512 KB/s", row.SpeedText);
        Assert.Equal("Transferring", row.Result);

        Show(h, Update(1, state: TftpTransferState.Completed, bytes: 2_097_152));
        Assert.Same(row, Assert.Single(h.Vm.Transfers));
        Assert.Equal(("Done", 100d, false), (row.Result, row.Percent, row.IsError));

        h.Data.Settings.Language = "ko";
        Assert.True(new SettingsViewModel(h.Vm) { LanguageIndex = 1 }.Save());
        Assert.Equal(("PC → 장비", "완료"), (row.Direction, row.Result));
    }

    [Fact]
    public async Task A_missing_file_keeps_the_requested_name_and_says_why()
    {
        var h = await Running();
        Show(h, Update(1, "pxelinux.cfg/default", TftpTransferState.Failed, bytes: 0, total: null, error: "not-found"));
        var row = Assert.Single(h.Vm.Transfers);
        Assert.Equal("pxelinux.cfg/default", row.File);
        Assert.Equal("192.168.100.100", row.Device);
        Assert.True(row.IsError);
        Assert.Contains("File not found", row.Result);
        Assert.False(row.HasPercent);
        // 시작도 못 한 것에는 크기를 보이지 않는다
        Assert.Equal("", row.ProgressText);
    }

    [Theory]
    [InlineData("not-found"), InlineData("exists"), InlineData("write-disabled"), InlineData("access-denied")]
    [InlineData("file-name"), InlineData("not-a-file"), InlineData("too-large"), InlineData("disk-full"), InlineData("io")]
    [InlineData("busy"), InlineData("unsupported-mode"), InlineData("protocol"), InlineData("stalled"), InlineData("timeout")]
    [InlineData("peer-error"), InlineData("replaced"), InlineData("stopped"), InlineData("network")]
    public async Task Every_transfer_error_has_text(string code)
    {
        foreach (var language in new[] { "ko", "en" })
        {
            var h = await Running(language);
            Show(h, Update(1, state: TftpTransferState.Failed, error: code));
            // 문구 없이 코드가 그대로 보이면 안 된다
            var text = Core.Text.Strings.Get("tftp." + code, language);
            Assert.Contains(text, Assert.Single(h.Vm.Transfers).Result);
        }
    }

    [Fact]
    public async Task Names_from_devices_are_cleaned()
    {
        var h = await Running();
        Show(h, Update(1, "a\u0007\u202E\nb" + new string('x', 500)));
        var file = h.Vm.Transfers[0].File;
        Assert.StartsWith("a bx", file);
        Assert.True(file.Length <= 200);
    }

    [Fact]
    public async Task Updates_are_batched_and_only_twenty_rows_are_kept()
    {
        var h = await Running();
        h.Vm.OnTransfer(Update(1, bytes: 1));
        h.Vm.OnTransfer(Update(1, bytes: 2));
        Assert.Empty(h.Vm.Transfers);
        h.Advance(0.25);
        Assert.Single(h.Vm.Transfers);

        Show(h, Enumerable.Range(2, 30).Select(i => Update(i, "f" + i, TftpTransferState.Completed)).ToArray());
        Assert.Equal(20, h.Vm.Transfers.Count);
        Assert.Equal("f31", h.Vm.Transfers[0].File);
        // 진행 중인 것은 끝난 것보다 오래 남긴다
        Assert.Contains(h.Vm.Transfers, t => t.File == "fw.bin");
    }

    [Fact]
    public async Task A_request_from_a_leased_device_reaches_the_list()
    {
        var h = await Running();
        h.Grant(MacA, "192.168.100.100");
        Assert.True(h.Vm.Tftp.IsAllowed("eth", IPAddress.Parse("192.168.100.100")));
        Assert.False(h.Vm.Tftp.IsAllowed("eth", IPAddress.Parse("192.168.100.101")));
    }

    // ---- 창 ----

    private static T Named<T>(Window window, string name) where T : Control
        => window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    /// <summary>전송 작업들은 화면 스레드 밖에서 묻는다. 그 어댑터에서 통신할 수 있는 고정 IP 장비만 허용한다.</summary>
    [Fact]
    public async Task A_static_device_may_use_tftp_only_while_it_is_reachable()
    {
        var h = await Running();
        var (near, far) = (IPAddress.Parse("192.168.100.50"), IPAddress.Parse("192.168.0.50"));
        bool Allowed(IPAddress ip, string id = "eth") => Task.Run(() => h.Vm.Tftp.IsAllowed(id, ip)).Result;
        Assert.False(Allowed(near));
        h.Control.Hear("eth", MacA, near.ToString());
        h.Control.Hear("eth", MacB, far.ToString());
        Assert.True(Allowed(near));
        Assert.False(Allowed(near, "usb"));
        Assert.False(Allowed(far));
        await h.Vm.ConnectAsync(h.Card(MacB));
        Assert.True(Allowed(far));
        // DHCP로 바뀐 장비의 옛 주소
        h.Grant(MacA, "192.168.100.100");
        Assert.False(Allowed(near));
        await h.Vm.StopAsync();
        Assert.False(Allowed(far));
    }

    [AvaloniaFact]
    public async Task Settings_window_has_the_tftp_controls_with_the_warning_below_the_box()
    {
        var h = await Ready(tftp: false);
        var window = new SettingsWindow(new SettingsViewModel(h.Vm)) { Height = 1700 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var box = Named<CheckBox>(window, "TftpBox");
        var note = Named<TextBlock>(window, "TftpNote");
        Assert.False(box.IsChecked);
        Assert.True(note.IsVisible);
        Assert.True(note.Bounds.Top >= box.Bounds.Bottom);
        Assert.Equal(_folder.FullName, Named<TextBox>(window, "TftpFolderBox").Text);
        Assert.True(Named<Button>(window, "TftpBrowseButton").IsVisible);
        Named<CheckBox>(window, "TftpWriteBox");
        Named<TextBox>(window, "BootFileBox");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Main_window_shows_a_collapsible_transfer_list()
    {
        var h = await Running();
        var window = new MainWindow(h.Vm);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var panel = Named<Control>(window, "TransferPanel");
        Assert.True(panel.IsVisible);
        Show(h, Update(1));
        Dispatcher.UIThread.RunJobs();
        var list = Named<ScrollViewer>(window, "TransferScroll");
        Assert.True(list.IsVisible);
        h.Vm.TransfersExpanded = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(list.IsVisible);
        Assert.True(panel.IsVisible);
        window.CloseForExit();
    }
}
