using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SimpleDhcp.Platform;

/// <summary>알림 소리. 바로 돌아오고 실패해도 예외를 내지 않는다.</summary>
public interface INoticeSound
{
    void Play();
}

/// <summary>소리를 못 내도 알림은 떠야 하므로 어떤 실패도 밖으로 내보내지 않는다.</summary>
internal sealed partial class NoticeSound(Action<byte[]> play, byte[] wav) : INoticeSound
{
    private const uint SndMemory = 0x4, SndNoDefault = 0x2;
    private static readonly string[][] LinuxPlayers = [["pw-play"], ["paplay"], ["aplay", "-q"]];
    private int _busy;

    public static NoticeSound ForThisOS(byte[] wav)
        => new(OperatingSystem.IsWindows() ? PlayWindows : PlayLinux, wav);

    public void Play()
    {
        if (Interlocked.Exchange(ref _busy, 1) != 0) return;
        _ = Task.Run(() =>
        {
            try { play(wav); }
            catch (Exception e) { Trace.TraceWarning("Notice sound failed: {0}", e.Message); }
            finally { Interlocked.Exchange(ref _busy, 0); }
        });
    }

    // 끝날 때까지 막는다. 그동안 배열이 살아 있어야 한다
    private static void PlayWindows(byte[] sound)
    {
        if (!PlaySound(sound, 0, SndMemory | SndNoDefault)) Trace.TraceWarning("PlaySound failed");
    }

    private static void PlayLinux(byte[] sound)
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(file, sound);
            foreach (var player in LinuxPlayers)
            {
                try
                {
                    var info = new ProcessStartInfo(player[0], [.. player[1..], file])
                    {
                        UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true,
                    };
                    using var process = Process.Start(info);
                    if (process is null) continue;
                    if (!process.WaitForExit(5000)) process.Kill();
                    else if (process.ExitCode == 0) return;
                }
                catch (System.ComponentModel.Win32Exception) { } // 설치되지 않은 재생기
            }
        }
        finally { File.Delete(file); }
    }

    [LibraryImport("winmm.dll", EntryPoint = "PlaySoundW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PlaySound(byte[] sound, nint module, uint flags);
}
