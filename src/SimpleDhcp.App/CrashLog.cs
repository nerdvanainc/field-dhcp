using System.Text;

namespace SimpleDhcp.App;

/// <summary>
/// 처리되지 않은 예외를 데이터 폴더의 crash.log에 덧붙여 쓴다. 예외 텍스트만 기록한다.
/// 로그를 쓰다 실패해도 앱을 더 망가뜨리지 않도록 예외는 삼킨다.
/// </summary>
internal static class CrashLog
{
    private const long MaxBytes = 256 * 1024;
    private const int MaxKeepAlive = 20;

    /// <summary>
    /// 화면 스레드 예외 뒤에 앱을 살려 둘지. 시작 전의 예외를 살리면 창 없이 잠금만 남고,
    /// 같은 오류가 끝없이 반복되면 살리는 의미가 없다.
    /// </summary>
    internal static bool ShouldKeepAlive(bool started, int handledCount) => started && handledCount <= MaxKeepAlive;

    internal static bool Write(string path, string source, Exception? ex, DateTimeOffset now)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length > MaxBytes) File.Delete(path);
            File.AppendAllText(path,
                $"[{now:yyyy-MM-dd HH:mm:ss zzz}] {source}{Environment.NewLine}{ex?.ToString() ?? "(no exception object)"}{Environment.NewLine}{Environment.NewLine}",
                new UTF8Encoding(false));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
