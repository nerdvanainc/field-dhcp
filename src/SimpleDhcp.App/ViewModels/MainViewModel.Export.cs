using System.Diagnostics;
using System.Globalization;
using SimpleDhcp.Core;
using SimpleDhcp.Core.Export;

namespace SimpleDhcp.App.ViewModels;

/// <summary>이번 실행에서 본 장비를 CSV로 내보낸다(설계 12장).</summary>
public sealed partial class MainViewModel
{
    /// <summary>장비와 마지막으로 본 때.</summary>
    private readonly Dictionary<MacAddress, DateTimeOffset> _seen = new();

    public bool CanExport => _seen.Count > 0;
    /// <summary>머리의 셋째 줄(부여 범위, CSV 저장)에 보일 것이 있는지. 빈 줄이 간격을 차지하지 않게 한다.</summary>
    public bool ShowSubRow => SubText.Length > 0 || CanExport;

    private void RaiseExport()
    {
        Raise(nameof(CanExport));
        Raise(nameof(ShowSubRow));
    }

    /// <summary>파일 이름을 제안해 쓸 곳을 고르게 한다. 취소하면 null.</summary>
    public Func<string, Task<Stream?>>? PickExportFile { get; set; }

    private void MarkSeen(MacAddress mac)
    {
        if (Device(mac) is null) return;
        _seen[mac] = _deps.Time.GetUtcNow();
        RaiseExport();
    }

    internal IReadOnlyList<DeviceRow> ExportRows() => Devices.Where(c => _seen.ContainsKey(c.Mac)).Select(card =>
    {
        var record = _data.Leases.FirstOrDefault(r => r.Mac == card.MacText);
        return new DeviceRow(card.Alias, card.IpText, card.MacText, card.Vendor, card.HostName, card.IsStatic ? DeviceKind.Static : DeviceKind.Dhcp,
            card.IsStatic ? card.FirstFoundAt : record?.FirstSeenAt, _seen[card.Mac], card.Services.Select(s => s.Info).ToList(),
            card.AdapterId is { } id ? NameOf(id) : "");
    }).ToList();

    public async Task ExportAsync()
    {
        if (!CanExport || PickExportFile is null) return;
        CommitPendingEdit();
        var name = "devices-" + _deps.Time.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".csv";
        try
        {
            await using var stream = await PickExportFile(name);
            if (stream is null) return;
            // 대화상자가 열려 있는 동안 바뀐 것까지 담는다
            var bytes = DeviceCsv.Encode(DeviceCsv.Build(ExportRows(), Language, _deps.Time.LocalTimeZone));
            await stream.WriteAsync(bytes);
            await stream.FlushAsync();
            Remove("app.export-failed");
            RaiseState();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Trace.TraceWarning("Cannot export the device list: {0}", e.Message);
            Add(AppMessage(null, "app.export-failed", e.Message));
            RaiseState();
        }
    }
}
