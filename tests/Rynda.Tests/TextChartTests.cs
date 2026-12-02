using Rynda.Cli;
using Rynda.Core;

namespace Rynda.Tests;

/* График строкой: слева — начало окна, справа — конец; пустой отрезок — пробел; точки вне окна не рисуются */
public class TextChartTests
{
    static readonly DateTimeOffset From = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
    static readonly DateTimeOffset To = From.AddHours(1);

    static ChartPoint At(double minutes, double v) => new(From.AddMinutes(minutes), v);

    [Fact]
    public void Left_is_start_right_is_end_and_gaps_are_spaces()
    {
        var s = TextChart.Render([At(0, 100), At(60, 0)], From, To, 100);
        Assert.Equal(TextChart.Width, s.Length);
        Assert.Equal('█', s[0]);
        Assert.Equal('▁', s[^1]);   // ноль — нижний блок, а не пропуск
        Assert.Equal(new string(' ', TextChart.Width - 2), s[1..^1]);
    }

    [Fact]
    public void Points_outside_window_are_dropped_not_clamped()
    {
        var s = TextChart.Render([At(-30, 100), At(90, 100), At(30, 50)], From, To, 100);
        Assert.Equal(' ', s[0]);
        Assert.Equal(' ', s[^1]);
        Assert.Single(s, c => c != ' ');
    }

    /* В отрезке — наибольшее: короткий пик не теряется */
    [Fact]
    public void Bucket_keeps_peak()
    {
        var s = TextChart.Render([At(0, 10), At(0.1, 100), At(0.2, 10)], From, To, 100);
        Assert.Equal('█', s[0]);
    }

    /* Шкала: больше шкалы — верхний блок, а не выход за край */
    [Fact]
    public void Values_above_scale_are_capped()
    {
        Assert.Equal('█', TextChart.Render([At(10, 250)], From, To, 100).Trim()[0]);
        Assert.Equal('▅', TextChart.Render([At(10, 0.6)], From, To, 1).Trim()[0]);
    }
}
