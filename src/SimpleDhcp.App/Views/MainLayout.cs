using Avalonia;
using Avalonia.Controls;

namespace SimpleDhcp.App.Views;

/// <summary>
/// 메인 창의 세로 배치. 자식은 어댑터 목록, 상태 줄, 안내, 장비 목록, TFTP 순서다.
/// 창이 낮으면 장비 목록과 상태 줄의 자리를 먼저 떼고, 남은 높이를 나머지 세 칸이 나눠 각자 스크롤한다.
/// </summary>
public sealed class MainLayout : Panel
{
    /// <summary>장비 목록에 남기는 높이. 카드 하나가 보이는 크기다.</summary>
    private const double CardsMin = 110;
    private const int State = 1, Cards = 3;
    /// <summary>
    /// 줄어드는 칸과 먼저 떼어 주는 높이. 어댑터는 제목과 한 줄이, TFTP는 제목과 파일 이름이 보이는 크기다.
    /// </summary>
    private static readonly (int Index, double Floor)[] Shrinkable = [(0, 108), (2, 40), (4, 56)];

    private readonly double[] _heights = new double[5];

    protected override Size MeasureOverride(Size available)
    {
        var whole = new Size(available.Width, double.PositiveInfinity);
        foreach (var child in Children)
        {
            child.Measure(whole);
            _heights[Children.IndexOf(child)] = child.DesiredSize.Height;
        }
        if (!double.IsInfinity(available.Height))
        {
            var left = Math.Max(0, available.Height - _heights[State] - CardsMin);
            var floors = Shrinkable.Select(c => Math.Min(_heights[c.Index], c.Floor)).ToArray();
            var scale = floors.Sum() > left ? left / floors.Sum() : 1;
            var spare = Math.Max(0, left - floors.Sum());
            var used = 0.0;
            // 남은 높이는 덜 모자란 칸부터 채우고, 그래도 모자란 칸들이 똑같이 나눈다
            var count = Shrinkable.Length;
            foreach (var i in Enumerable.Range(0, Shrinkable.Length).OrderBy(i => _heights[Shrinkable[i].Index] - floors[i]))
            {
                var index = Shrinkable[i].Index;
                var more = Math.Min(_heights[index] - floors[i], spare / count--);
                spare -= more;
                var height = floors[i] * scale + more;
                used += height;
                // 다 들어가는 칸은 다시 재지 않는다. 높이를 묶어 재면 내용이 늘어도 여기로 알려 오지 않는다
                if (height >= _heights[index]) continue;
                _heights[index] = height;
                Children[index].Measure(new Size(available.Width, height));
            }
            _heights[Cards] = Math.Max(0, available.Height - _heights[State] - used);
            Children[Cards].Measure(new Size(available.Width, _heights[Cards]));
        }
        return new Size(Children.Max(c => c.DesiredSize.Width),
            double.IsInfinity(available.Height) ? _heights.Sum() : available.Height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        var y = 0.0;
        for (var i = 0; i < Children.Count; i++)
        {
            Children[i].Arrange(new Rect(0, y, final.Width, _heights[i]));
            y += _heights[i];
        }
        return final;
    }
}
