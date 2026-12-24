using System.ComponentModel;
using System.Diagnostics;

namespace SimpleDhcp.Platform;

/// <summary>Elevate는 Windows의 runas와 Linux의 pkexec다. Sudo는 명령줄 시험용이며 Linux에서만 쓴다.</summary>
public enum HelperLaunchMethod { Elevate, Sudo }

/// <summary>Code가 null이면 사용자가 거절한 것이다.</summary>
internal sealed class ElevationException(string? code) : Exception(code ?? "Elevation was cancelled")
{
    public string? Code { get; } = code;
}

internal interface IHelperProcess : IDisposable
{
    int Id { get; }
    Task<int> WaitForExitAsync(CancellationToken cancel);
    /// <summary>이 종료 코드가 사용자의 거절을 뜻하는지.</summary>
    bool IsCancelledExit(int code);
}

/// <summary>같은 프로그램을 권한을 올려 띄운다.</summary>
internal static class ElevatedProcess
{
    private const int ErrorCancelled = 1223;

    public static bool IsCancellation(bool pkexec, int code) => pkexec && code is 126 or 127;

    /// <param name="entryAssembly">dotnet으로 실행 중일 때 넘길 dll 경로.</param>
    public static ProcessStartInfo CreateStartInfo(
        bool windows, HelperLaunchMethod method, string program, string? entryAssembly,
        IReadOnlyList<string> args, Func<string, string?> findTool)
    {
        var command = new List<string>();
        if (entryAssembly is not null && Path.GetFileNameWithoutExtension(program).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            command.Add(entryAssembly);
        command.AddRange(args);

        ProcessStartInfo info;
        if (windows)
        {
            // runas는 ShellExecute에서만 된다
            info = new(program) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        }
        else
        {
            var tool = method == HelperLaunchMethod.Sudo
                ? findTool("sudo") ?? throw new ElevationException(ErrorCodes.HelperLaunchFailed)
                : findTool("pkexec") ?? throw new ElevationException(ErrorCodes.PkexecMissing);
            info = new(tool) { UseShellExecute = false };
            command.Insert(0, program);
        }
        foreach (var arg in command) info.ArgumentList.Add(arg);
        return info;
    }

    public static IHelperProcess Start(HelperLaunchMethod method, IReadOnlyList<string> args)
    {
        var program = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine the program path");
        // 단일 파일 배포에서는 Location이 비어 있다. dotnet으로 실행할 때만 필요하다
        var entry = System.Reflection.Assembly.GetEntryAssembly() is { } assembly
            ? Path.Combine(AppContext.BaseDirectory, assembly.GetName().Name + ".dll") : null;
        var info = CreateStartInfo(OperatingSystem.IsWindows(), method, program, entry, args, SystemTools.FindLinux);
        try
        {
            var process = Process.Start(info) ?? throw new ElevationException(ErrorCodes.HelperLaunchFailed);
            return new Running(process, !OperatingSystem.IsWindows() && method == HelperLaunchMethod.Elevate);
        }
        catch (Win32Exception e) when (OperatingSystem.IsWindows() && e.NativeErrorCode == ErrorCancelled)
        {
            throw new ElevationException(null);
        }
    }

    private sealed class Running(Process process, bool pkexec) : IHelperProcess
    {
        public int Id { get; } = process.Id;

        public async Task<int> WaitForExitAsync(CancellationToken cancel)
        {
            await process.WaitForExitAsync(cancel).ConfigureAwait(false);
            return process.ExitCode;
        }

        public bool IsCancelledExit(int code) => IsCancellation(pkexec, code);

        // 권한 프로세스는 연결이 끊기면 스스로 끝난다
        public void Dispose() => process.Dispose();
    }
}
