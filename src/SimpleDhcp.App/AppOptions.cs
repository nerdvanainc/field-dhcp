namespace SimpleDhcp.App;

/// <summary>명령줄 인자. --helper는 여기 오기 전에 처리한다.</summary>
public sealed record AppOptions(bool Demo, bool Quit, string? Language, string? ScreenshotFolder)
{
    public const string Usage = "Usage: SimpleDhcp [--demo [--lang ko|en] [--screenshot <folder>]] | [--quit]";

    public static bool TryParse(string[] args, out AppOptions options)
    {
        bool demo = false, quit = false;
        string? language = null, folder = null;
        options = new AppOptions(false, false, null, null);
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--demo": demo = true; break;
                case "--quit": quit = true; break;
                case "--lang" when i + 1 < args.Length && args[i + 1] is "ko" or "en": language = args[++i]; break;
                case "--screenshot" when i + 1 < args.Length: folder = args[++i]; break;
                default: return false;
            }
        }
        // 화면 캡처와 언어 강제는 실제 데이터를 쓰지 않는 데모에서만 허용한다
        if (!demo && (folder is not null || language is not null)) return false;
        options = new AppOptions(demo, quit, language, folder);
        return true;
    }
}
