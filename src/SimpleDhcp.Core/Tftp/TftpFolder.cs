using System.Runtime.InteropServices;

namespace SimpleDhcp.Core.Tftp;

/// <summary>파일을 열지 못한 이유. Code는 화면 문구의 열쇠다.</summary>
public sealed class TftpFileException(string code, Exception? inner = null) : IOException(code, inner)
{
    public string Code { get; } = code;
}

/// <summary>
/// 폴더 하나 안의 파일만 연다. 이름은 장비가 보낸 것이라 믿지 않는다.
/// 링크는 끝까지 따라간 실제 경로가 폴더 안일 때만 열고, 열 때도 그 경로를 쓴다.
/// </summary>
public sealed class TftpFolder
{
    public const long DefaultMaxFileSize = 512L * 1024 * 1024;
    private const int MaxName = 512, MaxSegment = 255, MaxLinks = 32;
    private static readonly char[] Forbidden = [':', '<', '>', '"', '|', '?', '*', '\uFFFD'];
    private static readonly char[] Separators = ['/', '\\'];

    public TftpFolder(string root, long maxFileSize = DefaultMaxFileSize)
    {
        Root = Path.GetFullPath(root);
        MaxFileSize = Math.Clamp(maxFileSize, 0, DefaultMaxFileSize);
    }

    public string Root { get; }
    public long MaxFileSize { get; }

    /// <summary>읽기용으로 연다. 실패하면 <see cref="TftpFileException"/>.</summary>
    public FileStream OpenRead(string name)
    {
        var (root, segments) = Prepare(name);
        return Guard(() =>
        {
            var path = Resolve(root, segments);
            if (Directory.Exists(path)) throw new TftpFileException("not-a-file");
            if (!File.Exists(path)) throw new TftpFileException("not-found");
            // FIFO 같은 특수 파일은 여는 것만으로 멈추므로 열기 전에 확인한다
            if (!IsRegularFile(path)) throw new TftpFileException("not-a-file");
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length <= MaxFileSize) return stream;
            stream.Dispose();
            throw new TftpFileException("too-large");
        });
    }

    /// <summary>같은 폴더의 임시 파일을 만든다. 하위 폴더는 새로 만들지 않고, 있는 파일은 덮어쓰지 않는다.</summary>
    public TftpUpload CreateUpload(string name)
    {
        var (root, segments) = Prepare(name);
        return Guard(() =>
        {
            var parent = Resolve(root, segments[..^1]);
            if (!Directory.Exists(parent)) throw new TftpFileException("not-found");
            var target = Path.Combine(parent, segments[^1]);
            if (Exists(target)) throw new TftpFileException("exists");
            var temp = Path.Combine(parent, $".tftp-{Guid.NewGuid():N}.part");
            return new TftpUpload(new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None), temp, target, MaxFileSize);
        });
    }

    /// <summary>파일 시스템 예외를 코드로 바꾼다.</summary>
    internal static T Guard<T>(Func<T> action)
    {
        try { return action(); }
        catch (Exception e) when (e is not TftpFileException and (IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException))
        {
            throw new TftpFileException(Code(e), e);
        }
    }

    private static string Code(Exception e) => e switch
    {
        UnauthorizedAccessException => "access-denied",
        FileNotFoundException or DirectoryNotFoundException => "not-found",
        PathTooLongException or ArgumentException or NotSupportedException => "file-name",
        // Windows는 ERROR_DISK_FULL과 ERROR_HANDLE_DISK_FULL, Linux는 ENOSPC
        IOException when IsDiskFull(e.HResult) => "disk-full",
        // 다른 프로그램이 쓰고 있는 파일(ERROR_SHARING_VIOLATION)
        IOException when OperatingSystem.IsWindows() && (e.HResult & 0xFFFF) == 0x20 => "access-denied",
        _ => "io",
    };

    private static bool IsDiskFull(int result)
        => OperatingSystem.IsWindows() ? (result & 0xFFFF) is 0x70 or 0x27 : result == 28;

    private (string Root, string[] Segments) Prepare(string name)
    {
        var segments = Split(name) ?? throw new TftpFileException("file-name");
        return Guard(() =>
        {
            // 공유 폴더 자체가 링크일 수 있으므로 실제 경로를 기준으로 삼는다
            var root = Canonical(Root, 0);
            if (!Directory.Exists(root)) throw new TftpFileException("not-found");
            return (root, segments);
        });
    }

    /// <summary>쓸 수 없는 이름이면 null. 두 OS에서 같게 동작하도록 Windows의 제한을 어디서나 적용한다.</summary>
    private static string[]? Split(string name)
    {
        if (name.Length is 0 or > MaxName || name.Any(c => char.IsControl(c) || Forbidden.Contains(c))) return null;
        // 앞의 구분자 하나는 공유 폴더를 뜻한다. 둘이면 UNC다
        if (Separators.Contains(name[0])) name = name[1..];
        if (name.Length == 0 || Separators.Contains(name[0]) || Separators.Contains(name[^1])) return null;
        var segments = name.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        // 끝의 점과 공백은 Windows가 지워 버려 다른 이름이 된다. "."과 ".."도 여기서 걸린다
        return segments.All(s => s.Length <= MaxSegment && s[^1] is not ('.' or ' ') && !IsReserved(s)) ? segments : null;
    }

    private static bool IsReserved(string segment)
    {
        var dot = segment.IndexOf('.');
        var stem = (dot < 0 ? segment : segment[..dot]).TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return true;
        return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
            && (char.IsAsciiDigit(stem[3]) || stem[3] is '¹' or '²' or '³');
    }

    /// <summary>root 아래의 실제 경로. 중간이든 끝이든 링크가 밖을 가리키면 거부한다.</summary>
    private static string Resolve(string root, string[] segments)
    {
        var path = root;
        foreach (var segment in segments)
        {
            path = Follow(Path.Combine(path, segment), 0);
            if (!IsInside(root, path)) throw new TftpFileException("file-name");
        }
        return path;
    }

    /// <summary>경로의 마지막 항목이 링크면 대상의 실제 경로로 바꾼다. 앞부분은 이미 실제 경로여야 한다.</summary>
    private static string Follow(string path, int depth)
    {
        if (new FileInfo(path).LinkTarget is not { } target) return path;
        if (depth >= MaxLinks) throw new TftpFileException("file-name");
        if (target.StartsWith(@"\\?\", StringComparison.Ordinal) || target.StartsWith(@"\??\", StringComparison.Ordinal))
            target = target[4..];
        return Canonical(Path.GetFullPath(target, Path.GetDirectoryName(path)!), depth + 1);
    }

    /// <summary>모든 단계의 링크를 푼다. 대상 경로의 중간에도 링크가 있을 수 있다.</summary>
    private static string Canonical(string path, int depth)
    {
        var current = Path.GetPathRoot(path)!;
        foreach (var segment in path[current.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            current = Follow(Path.Combine(current, segment), depth);
        return current;
    }

    private static bool IsInside(string root, string path)
    {
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>끊어진 링크도 "있다"로 본다.</summary>
    private static bool Exists(string path)
        => File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget != null;

    // .NET에는 Unix의 파일 종류를 묻는 방법이 없다. struct statx는 모든 아키텍처에서 배치가 같다
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int directory, byte[] path, int flags, uint mask, byte[] result);

    private static bool IsRegularFile(string path)
    {
        if (OperatingSystem.IsWindows()) return true;
        const int currentDirectory = -100, modeOffset = 28, typeMask = 0xF000, regular = 0x8000;
        const uint typeOnly = 1;
        var result = new byte[256];
        try
        {
            return Statx(currentDirectory, [.. System.Text.Encoding.UTF8.GetBytes(path), 0], 0, typeOnly, result) == 0
                && (BitConverter.ToUInt16(result, modeOffset) & typeMask) == regular;
        }
        catch (EntryPointNotFoundException)
        {
            // 오래된 libc. 특수 파일은 길이가 0이므로 길이가 있는 것만 연다
            return new FileInfo(path).Length > 0;
        }
    }
}

/// <summary>받는 중인 파일. <see cref="Commit"/> 없이 버리면 임시 파일을 지운다.</summary>
public sealed class TftpUpload : IDisposable
{
    private readonly FileStream _stream;
    private readonly string _temp, _target;
    private readonly long _maxSize;
    private long _length;
    private bool _done;

    internal TftpUpload(FileStream stream, string temp, string target, long maxSize)
        => (_stream, _temp, _target, _maxSize) = (stream, temp, target, maxSize);

    public void Write(ReadOnlySpan<byte> data)
    {
        if (data.Length > _maxSize - _length) throw new TftpFileException("too-large");
        try { _stream.Write(data); }
        catch (IOException e) { TftpFolder.Guard<int>(() => throw e); }
        _length += data.Length;
    }

    /// <summary>임시 파일을 요청한 이름으로 바꾼다. 그 사이에 같은 이름이 생겼으면 "exists"로 실패한다.</summary>
    public void Commit()
    {
        TftpFolder.Guard(() =>
        {
            _stream.Dispose();
            try { File.Move(_temp, _target, overwrite: false); }
            catch (IOException e) when (File.Exists(_target) || Directory.Exists(_target)) { throw new TftpFileException("exists", e); }
            return 0;
        });
        _done = true;
    }

    public void Dispose()
    {
        if (_done) return;
        _done = true;
        try
        {
            // 디스크가 가득 차면 닫을 때도 실패할 수 있다
            try { _stream.Dispose(); }
            finally { File.Delete(_temp); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
