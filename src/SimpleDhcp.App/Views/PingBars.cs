using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using SimpleDhcp.Core.Pinging;

namespace SimpleDhcp.App.Views;

/// <summary>최근 60회의 응답 시간 막대. 실패는 색과 함께 빈 테두리와 X로 구별한다.</summary>
public sealed class PingBars : Control
{
    private const int Slots = 60;
    private const double FullScaleMinimumMs = 10;

    public static readonly StyledProperty<IReadOnlyList<PingSample>?> SamplesProperty =
        AvaloniaProperty.Register<PingBars, IReadOnlyList<PingSample>?>(nameof(Samples));

    private static readonly IBrush Ok = new SolidColorBrush(Color.Parse("#2FBF8F"));
    private static readonly IPen Fail = new Pen(new SolidColorBrush(Color.Parse("#F0867A")), 1);
    private static readonly IPen Baseline = new Pen(new SolidColorBrush(Color.Parse("#353A43")), 1);

    static PingBars() => AffectsRender<PingBars>(SamplesProperty);

    public IReadOnlyList<PingSample>? Samples
    {
        get => GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        context.DrawLine(Baseline, new Point(0, height - 0.5), new Point(width, height - 0.5));
        if (Samples is not { Count: > 0 } samples) return;

        var slot = width / Slots;
        var bar = Math.Max(2, slot - 2);
        var top = Math.Max(FullScaleMinimumMs, samples.Max(s => s.Ms ?? 0));
        // 최신이 오른쪽 끝에 오게 한다
        for (var i = 0; i < samples.Count; i++)
        {
            var x = width - (samples.Count - i) * slot;
            if (samples[i].Ms is { } ms)
            {
                var h = Math.Max(3, ms / top * (height - 2));
                context.FillRectangle(Ok, new Rect(x, height - h, bar, h));
                continue;
            }
            var box = new Rect(x + 0.5, 0.5, bar - 1, height - 1);
            context.DrawRectangle(null, Fail, box);
            var cross = Math.Min(box.Height, box.Width * 2);
            var y = (height - cross) / 2;
            context.DrawLine(Fail, new Point(box.Left, y), new Point(box.Right, y + cross));
            context.DrawLine(Fail, new Point(box.Right, y), new Point(box.Left, y + cross));
        }
    }
}
