using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SimpleDhcp.Platform;

/// <summary>.NET에 없는 O_NOFOLLOW 열기와 폴더 fsync. Linux(x64, arm64) 전용.</summary>
internal static partial class UnixFile
{
    private const int ReadOnly = 0, NonBlock = 0x800, CloseOnExec = 0x80000;
    private const int NoEntry = 2;

    // O_NOFOLLOW 값은 구조마다 다르다
    private static int NoFollow => RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 ? 0x8000 : 0x20000;

    public static FileStream OpenReadNoFollow(string path)
    {
        // NonBlock은 FIFO가 놓여 있어도 멈추지 않게 한다
        var fd = Open(path, ReadOnly | NonBlock | CloseOnExec | NoFollow);
        if (fd < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == NoEntry) throw new FileNotFoundException("Restore file not found");
            throw new InvalidDataException($"Cannot open the restore file (errno {error})");
        }
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            var stream = new FileStream(handle, FileAccess.Read);
            if (stream.CanSeek) return stream;
            stream.Dispose();
            throw new InvalidDataException("Restore path is not a regular file");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            handle.Dispose();
            throw new InvalidDataException("Restore path is not a regular file", e);
        }
    }

    /// <summary>이름 바꾸기와 삭제가 전원이 꺼져도 남게 한다. 실패해도 동작은 계속한다.</summary>
    public static void SyncDirectory(string path)
    {
        var fd = Open(path, ReadOnly | CloseOnExec);
        if (fd < 0) return;
        using var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (FSync(fd) != 0)
            System.Diagnostics.Trace.TraceWarning("fsync failed (errno {0})", Marshal.GetLastPInvokeError());
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int FSync(int fd);
}
