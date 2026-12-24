using Avalonia;

namespace SimpleDhcp.App.Services;

public readonly record struct ScreenArea(PixelRect WorkingArea, double Scaling);

public readonly record struct WindowBounds(PixelPoint Position, double Width, double Height);

/// <summary>저장한 위치와 크기를 지금의 모니터 구성에 맞춘다. 위치는 화소, 크기는 논리 단위다.</summary>
public static class WindowPlacement
{
    public const double DefaultWidth = 640, DefaultHeight = 600, MinWidth = 520, MinHeight = 360;
    /// <param name="screens">첫 항목이 주 모니터다.</param>
    public static WindowBounds Resolve(double? left, double? top, double? width, double? height, IReadOnlyList<ScreenArea> screens)
    {
        var w = width is >= MinWidth ? width.Value : DefaultWidth;
        var h = height is >= MinHeight ? height.Value : DefaultHeight;
        if (screens.Count == 0) return new WindowBounds(new PixelPoint((int)(left ?? 0), (int)(top ?? 0)), w, h);

        var primary = screens[0];
        var work = primary.WorkingArea;
        w = Math.Min(w, work.Width / primary.Scaling);
        h = Math.Min(h, work.Height / primary.Scaling);
        var pw = (int)(w * primary.Scaling);
        var ph = (int)(h * primary.Scaling);

        if (left is { } l && top is { } t)
        {
            var saved = new PixelPoint((int)l, (int)t);
            // 제목줄이 어느 모니터에든 잡을 만큼 보이면 그대로 둔다
            if (screens.Any(s => Grabbable(saved, pw, s))) return new WindowBounds(saved, w, h);
            return new WindowBounds(new PixelPoint(
                Math.Clamp(saved.X, work.X, Math.Max(work.X, work.Right - pw)),
                Math.Clamp(saved.Y, work.Y, Math.Max(work.Y, work.Bottom - ph))), w, h);
        }

        // 처음에는 주 모니터 가운데
        return new WindowBounds(new PixelPoint(Math.Max(work.X, work.X + (work.Width - pw) / 2), Math.Max(work.Y, work.Y + (work.Height - ph) / 2)), w, h);
    }

    private static bool Grabbable(PixelPoint p, int width, ScreenArea screen)
    {
        var bar = (int)(30 * screen.Scaling);
        var visible = new PixelRect(p.X, p.Y, width, bar).Intersect(screen.WorkingArea);
        return visible.Width >= 40 * screen.Scaling && visible.Height >= bar - 1;
    }
}
