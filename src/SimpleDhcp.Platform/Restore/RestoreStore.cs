using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SimpleDhcp.Core.Storage;

namespace SimpleDhcp.Platform;

internal sealed record RestoreAddressDto(string? Address, int Prefix);
internal sealed record RestoreEntryDto(
    string? AdapterId, string? AdapterName, string? Method, List<RestoreAddressDto?>? Addresses, string? PreviousConnection);
/// <summary>버전 2는 Entries, 버전 1은 항목 하나의 값이 바로 들어 있다. 둘을 섞은 것은 거부한다.</summary>
internal sealed record RestoreDto(
    int Version, List<RestoreEntryDto?>? Entries = null, string? AdapterId = null, string? AdapterName = null,
    string? Method = null, List<RestoreAddressDto?>? Addresses = null, string? PreviousConnection = null,
    bool? TimeServiceStopped = null, List<string?>? FirewallAdapters = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RestoreDto))]
internal sealed partial class RestoreContext : JsonSerializerContext;

/// <summary>
/// 복원 파일. 어댑터별 항목의 목록, 시간 서비스를 멈춘 표시, 방화벽 규칙을 연 어댑터이며, 바꿀 때마다 전체를 원자적으로 다시 쓴다.
/// 관리자/root 프로세스가 읽으므로 내용을 믿지 않고 모든 값을 검증한다.
/// </summary>
public sealed partial class RestoreStore : IRestoreStore
{
    /// <summary>
    /// 동시에 켜는 16개에, 되돌리지 못해 남은 항목의 여유를 더했다.
    /// 가장 긴 항목(이름 256자가 \uXXXX로 늘고 주소 16개)은 약 3.2KB라 32개가 MaxBytes 안에 든다.
    /// </summary>
    internal const int MaxEntries = 32, MaxBytes = 128 * 1024;
    private const int MaxAddresses = 16, MaxName = 256, Version = 2;

    // 여러 어댑터의 읽고 고쳐 쓰기가 섞이지 않게 한다
    private readonly Lock _file = new();

    private readonly string _path;
    private readonly bool _protectDirectory;

    /// <param name="protectDirectory">Windows에서 저장 폴더의 권한을 관리자 전용으로 고정한다. 관리자 권한이 필요하다.</param>
    public RestoreStore(string path, bool protectDirectory = false)
    {
        _path = Path.GetFullPath(path);
        _protectDirectory = protectDirectory;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.\-]{0,14}\z")]
    private static partial Regex DeviceName();

    /// <summary>읽을 때 믿는 소유자(SID). 없으면 보호하는 저장소만 확인한다(Windows).</summary>
    internal Func<string, bool>? TrustedOwner { get; init; }

    public string FilePath => _path;

    /// <summary>
    /// 서버를 둘 띄우면 뒤의 것이 앞의 것의 복원 파일을 "남은 것"으로 보고 주소를 지운다. 잠금 파일로 막는다.
    /// </summary>
    public IDisposable? TryLock()
    {
        PrepareDirectory(Path.GetDirectoryName(_path)!);
        try
        {
            return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>링크나 읽을 수 없는 것이 그 자리에 있어도 true다.</summary>
    public bool Exists => File.Exists(_path) || new FileInfo(_path).LinkTarget is not null;

    /// <summary>파일이 없으면 비어 있다. 내용이 잘못되었으면 InvalidDataException.</summary>
    public IReadOnlyList<SavedAddress> Load()
    {
        lock (_file) return Read().Entries;
    }

    public bool TimeServiceStopped
    {
        get { lock (_file) return Read().TimeStopped; }
    }

    public IReadOnlyList<string> FirewallAdapters
    {
        get { lock (_file) return Read().Firewall; }
    }

    public void SetFirewallAdapter(string adapterId, bool opened)
    {
        lock (_file)
        {
            var (entries, timeStopped, firewall) = Read();
            var at = firewall.FindIndex(id => Same(id, adapterId));
            if (opened == at >= 0) return;
            if (opened) firewall.Add(adapterId);
            else firewall.RemoveAt(at);
            Write(entries, timeStopped, firewall);
        }
    }

    public void Save(SavedAddress saved)
    {
        lock (_file)
        {
            var (entries, timeStopped, firewall) = Read();
            var at = entries.FindIndex(e => Same(e.AdapterId, saved.AdapterId));
            if (at < 0) entries.Add(saved);
            else entries[at] = saved;
            Write(entries, timeStopped, firewall);
        }
    }

    public void Delete(string adapterId)
    {
        lock (_file)
        {
            var (entries, timeStopped, firewall) = Read();
            if (entries.RemoveAll(e => Same(e.AdapterId, adapterId)) > 0) Write(entries, timeStopped, firewall);
        }
    }

    public void SetTimeServiceStopped(bool stopped)
    {
        lock (_file)
        {
            var (entries, timeStopped, firewall) = Read();
            if (timeStopped != stopped) Write(entries, stopped, firewall);
        }
    }

    // Windows의 어댑터 ID(GUID)는 대소문자를 가리지 않는다. Linux의 장치 이름은 가린다
    private static bool Same(string a, string b)
        => string.Equals(a, b, a.StartsWith('{') ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private (List<SavedAddress> Entries, bool TimeStopped, List<string> Firewall) Read()
    {
        byte[] bytes;
        try
        {
            using var stream = Open();
            var buffer = new byte[MaxBytes + 1];
            var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (length > MaxBytes) throw new InvalidDataException("Restore file is too large");
            bytes = buffer[..length];
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return ([], false, []);
        }

        try
        {
            ReadOnlySpan<byte> span = bytes;
            if (span.StartsWith("\uFEFF"u8)) span = span[3..];
            var dto = JsonSerializer.Deserialize(span, RestoreContext.Default.RestoreDto);
            return Validate(dto);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("Restore file is not valid JSON", e);
        }
    }

    /// <summary>남길 것이 없으면 파일을 지운다.</summary>
    private void Write(IReadOnlyList<SavedAddress> entries, bool timeStopped, IReadOnlyList<string> firewall)
    {
        if (entries.Count == 0 && !timeStopped && firewall.Count == 0)
        {
            File.Delete(_path);
            if (OperatingSystem.IsLinux()) UnixFile.SyncDirectory(Path.GetDirectoryName(_path)!);
            return;
        }
        var dto = new RestoreDto(Version, entries.Select(saved => (RestoreEntryDto?)new RestoreEntryDto(
            saved.AdapterId, saved.AdapterName, saved.Method.ToString(),
            saved.Addresses.Select(a => (RestoreAddressDto?)new RestoreAddressDto(a.Address.ToString(), a.PrefixLength)).ToList(),
            saved.PreviousConnection)).ToList(), TimeServiceStopped: timeStopped ? true : null,
            // 기록이 없으면 옛 프로그램이 그대로 읽는 형식이다. 있으면 옛 프로그램은 모르는 항목이라 거부한다
            FirewallAdapters: firewall.Count > 0 ? [.. firewall] : null);
        Validate(dto); // 읽지 못할 것은 쓰지 않는다
        var bytes = JsonSerializer.SerializeToUtf8Bytes(dto, RestoreContext.Default.RestoreDto);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Restore data is too large");

        var directory = Path.GetDirectoryName(_path)!;
        PrepareDirectory(directory);
        var temp = Path.Combine(directory, $"restore.{Guid.NewGuid():N}.tmp");
        try
        {
            // CreateNew는 그 이름의 링크를 따라가지 않는다
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(stream.SafeFileHandle,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                stream.Write(bytes);
                stream.Flush(true);
            }
            FileUtil.ReplaceAtomic(temp, _path);
            if (OperatingSystem.IsLinux()) UnixFile.SyncDirectory(directory);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private void PrepareDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            if (_protectDirectory) WindowsDirectoryGuard.Prepare(directory);
            else Directory.CreateDirectory(directory);
            return;
        }
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        if (!Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory, mode);
            File.SetUnixFileMode(directory, mode); // umask의 영향을 지운다
        }
        if (new DirectoryInfo(directory).LinkTarget is not null) throw new IOException("Restore directory is a symbolic link");
    }

    private FileStream Open()
    {
        if (OperatingSystem.IsLinux()) return UnixFile.OpenReadNoFollow(_path);
        var info = new FileInfo(_path);
        if (info.LinkTarget is not null) throw new InvalidDataException("Restore file is a link");
        var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (OperatingSystem.IsWindows()) CheckOwner(stream);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 폴더의 권한을 고정하기 전에 일반 사용자가 심어 둔 파일은 계속 고칠 수 있어 믿지 않는다.
    /// 바꿔치기되지 않게 연 핸들로 확인한다.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private void CheckOwner(FileStream stream)
    {
        var trusted = TrustedOwner ?? (_protectDirectory ? WindowsDirectoryGuard.IsTrustedOwner : null);
        if (trusted is null) return;
        var owner = stream.GetAccessControl().GetOwner(typeof(SecurityIdentifier))?.Value;
        if (owner is null || !trusted(owner)) throw new InvalidDataException("Restore file has an untrusted owner");
    }

    private static InvalidDataException Bad(string field) => new($"Invalid restore file: {field}");

    private static (List<SavedAddress> Entries, bool TimeStopped, List<string> Firewall) Validate(RestoreDto? dto)
    {
        if (dto is null) throw Bad("version");
        var flat = dto.AdapterId is not null || dto.AdapterName is not null || dto.Method is not null
            || dto.Addresses is not null || dto.PreviousConnection is not null;
        if (dto.Version == 1 && dto.Entries is null && dto.TimeServiceStopped is null && dto.FirewallAdapters is null)
            return ([ValidateEntry(new(dto.AdapterId, dto.AdapterName, dto.Method, dto.Addresses, dto.PreviousConnection))], false, []);
        if (dto.Version != Version || flat) throw Bad("version");
        var timeStopped = dto.TimeServiceStopped == true;
        var list = dto.Entries ?? [];
        var firewall = new List<string>();
        foreach (var id in dto.FirewallAdapters ?? [])
        {
            // Windows의 GUID 아니면 Linux의 장치 이름
            if (id is null || !(Guid.TryParseExact(id, "B", out _) || DeviceName().IsMatch(id))
                || firewall.Any(f => Same(f, id)) || firewall.Count >= MaxEntries) throw Bad("firewallAdapters");
            firewall.Add(id);
        }
        // 남길 것이 없는 파일은 쓰지 않고 지운다
        if (list.Count > MaxEntries || (list.Count == 0 && !timeStopped && firewall.Count == 0)) throw Bad("entries");
        var entries = new List<SavedAddress>();
        foreach (var item in list)
        {
            var entry = ValidateEntry(item ?? throw Bad("entries"));
            if (entries.Any(e => Same(e.AdapterId, entry.AdapterId))) throw Bad("adapterId");
            entries.Add(entry);
        }
        return (entries, timeStopped, firewall);
    }

    private static SavedAddress ValidateEntry(RestoreEntryDto dto)
    {
        // 숫자 문자열("7")은 받지 않는다
        if (!Enum.GetNames<AddressMethod>().Contains(dto.Method)) throw Bad("method");
        var method = Enum.Parse<AddressMethod>(dto.Method!);

        var id = dto.AdapterId ?? "";
        var idValid = method == AddressMethod.WindowsTemporary ? Guid.TryParseExact(id, "B", out _) : DeviceName().IsMatch(id);
        if (!idValid) throw Bad("adapterId");
        if (dto.AdapterName is not { Length: > 0 and <= MaxName } name || name.Any(char.IsControl)) throw Bad("adapterName");

        if (dto.PreviousConnection is { } previous
            && (method != AddressMethod.NetworkManager || !Guid.TryParseExact(previous, "D", out _) || previous.Length != 36))
            throw Bad("previousConnection");

        if (dto.Addresses is not { Count: <= MaxAddresses } list) throw Bad("addresses");
        var addresses = new List<AddedAddress>();
        foreach (var item in list)
        {
            // "10.1" 같은 줄임 표기는 받지 않는다
            if (item?.Address is not { } text || !IPAddress.TryParse(text, out var address)
                || address.AddressFamily != AddressFamily.InterNetwork || address.ToString() != text
                || !AddressRules.IsAssignable(address, item.Prefix) || addresses.Any(a => a.Address.Equals(address)))
                throw Bad("addresses");
            addresses.Add(new AddedAddress(address, item.Prefix));
        }
        return new SavedAddress(id, name, method, addresses, dto.PreviousConnection);
    }
}
