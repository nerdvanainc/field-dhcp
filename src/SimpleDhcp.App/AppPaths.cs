namespace SimpleDhcp.App;

/// <summary>
/// 사용자 데이터 폴더와 그 안의 파일. 복원 파일이 있는 시스템 폴더(ProgramData, /var/lib)와는 다르다.
/// </summary>
public static class AppPaths
{
    private const string Folder = "SimpleDhcp";

    /// <summary>실기 확인 때 진짜 사용자 데이터를 건드리지 않도록 폴더를 바꿀 수 있게 한다.</summary>
    public const string OverrideVariable = "SIMPLEDHCP_DATA_DIR";

    public static string DataDirectory => Resolve(
        Environment.GetEnvironmentVariable(OverrideVariable),
        // Linux는 폴더가 아직 없으면 빈 문자열을 돌려주므로 확인을 끈다
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify));

    internal static string Resolve(string? overridden, string appData)
        => string.IsNullOrWhiteSpace(overridden) ? Path.Combine(appData, Folder) : overridden;

    public static string DataFile(string directory) => Path.Combine(directory, "data.json");
    public static string CrashLogFile(string directory) => Path.Combine(directory, "crash.log");
}
