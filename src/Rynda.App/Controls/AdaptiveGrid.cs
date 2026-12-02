using Avalonia;
using Avalonia.Controls;

namespace Rynda.App.Controls;

/* Сетка одинаковых ячеек, у которой число колонок зависит от ширины: сколько влезает по MinItemWidth, но не больше MaxColumns
   (и не меньше одной). Высота ячеек — по самому высокому элементу строки. Так карточки серверов идут 3 → 2 → 1 колонки.
     <c:AdaptiveGrid MinItemWidth="374" MaxColumns="3" /> */
public class AdaptiveGrid : Panel
{
    public static readonly StyledProperty<double> MinItemWidthProperty = AvaloniaProperty.Register<AdaptiveGrid, double>(nameof(MinItemWidth), 300);
    public static readonly StyledProperty<int> MaxColumnsProperty = AvaloniaProperty.Register<AdaptiveGrid, int>(nameof(MaxColumns), 3);

    static AdaptiveGrid() => AffectsMeasure<AdaptiveGrid>(MinItemWidthProperty, MaxColumnsProperty);

    public double MinItemWidth { get => GetValue(MinItemWidthProperty); set => SetValue(MinItemWidthProperty, value); }
    public int MaxColumns { get => GetValue(MaxColumnsProperty); set => SetValue(MaxColumnsProperty, value); }

    int Columns(double width)
    {
        if (double.IsInfinity(width) || MinItemWidth <= 0) return Math.Max(1, MaxColumns);
        return Math.Clamp((int)Math.Floor(width / MinItemWidth), 1, Math.Max(1, MaxColumns));
    }

    /* Высоты строк: у каждой — по самому высокому элементу */
    double[] RowHeights(int columns)
    {
        var rows = new double[(Children.Count + columns - 1) / columns];
        for (var i = 0; i < Children.Count; i++) rows[i / columns] = Math.Max(rows[i / columns], Children[i].DesiredSize.Height);
        return rows;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var columns = Columns(availableSize.Width);
        var cell = double.IsInfinity(availableSize.Width) ? MinItemWidth : availableSize.Width / columns;
        foreach (var child in Children) child.Measure(new Size(cell, double.PositiveInfinity));
        return new Size(double.IsInfinity(availableSize.Width) ? cell * columns : availableSize.Width, RowHeights(columns).Sum());
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var columns = Columns(finalSize.Width);
        var cell = finalSize.Width / columns;
        var rows = RowHeights(columns);
        for (var i = 0; i < Children.Count; i++)
            Children[i].Arrange(new Rect(i % columns * cell, rows.Take(i / columns).Sum(), cell, rows[i / columns]));
        return new Size(finalSize.Width, rows.Sum());
    }
}
