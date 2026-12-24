using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SimpleDhcp.Core.Storage;

namespace SimpleDhcp.Platform;

internal sealed record RestoreAddressDto(string? Address, int Prefix);
internal sealed record RestoreDto(
    int Version, string? AdapterId, string? AdapterName, string? Method,
    List<RestoreAddressDto?>? Addresses, string? PreviousConnection);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(RestoreDto))]
internal sealed partial class RestoreContext : JsonSerializerContext;

/// <summary>
/// 복원 파일. 관리자/root 프로세스가 읽으므로 내용을 믿지 않고 모든 값을 검증한다.
/// </summary>
public sealed partial class RestoreStore : IRestoreStore
{
    private const int MaxBytes = 16 * 1024, MaxAddresses = 16, MaxName = 256, Version = 1;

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

    /// <summary>파일이 없으면 null. 내용이 잘못되었으면 InvalidDataException.</summary>
    public SavedAddress? Load()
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
            return null;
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

    public void Save(SavedAddress saved)
    {
        var dto = new RestoreDto(Version, saved.AdapterId, saved.AdapterName, saved.Method.ToString(),
            saved.Addresses.Select(a => (RestoreAddressDto?)new RestoreAddressDto(a.Address.ToString(), a.PrefixLength)).ToList(),
            saved.PreviousConnection);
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

    public void Delete()
    {
        if (!Exists) return;
        File.Delete(_path);
        if (OperatingSystem.IsLinux()) UnixFile.SyncDirectory(Path.GetDirectoryName(_path)!);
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
        return new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static SavedAddress Validate(RestoreDto? dto)
    {
        static InvalidDataException Bad(string field) => new($"Invalid restore file: {field}");

        if (dto is null || dto.Version != Version) throw Bad("version");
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
