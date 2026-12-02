using Avalonia;
using Avalonia.Controls;

namespace Rynda.App.Controls;

/* Панель с переносом строк, у которой строки заполнены от края до края: свободное место строки делится поровну между
   её элементами (flex-grow чипов группы в макете). Между элементами — Spacing по обеим осям. */
public class StretchWrapPanel : Panel
{
    public static readonly StyledProperty<double> SpacingProperty = AvaloniaProperty.Register<StretchWrapPanel, double>(nameof(Spacing), 8);

    static StretchWrapPanel() => AffectsMeasure<StretchWrapPanel>(SpacingProperty);

    public double Spacing { get => GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }

    /* Строки: индексы элементов и высота строки */
    List<(List<int> Items, double Height)> Rows(double width)
    {
        var rows = new List<(List<int>, double)>();
        var current = new List<int>();
        double x = 0, h = 0;
        for (var i = 0; i < Children.Count; i++)
        {
            var w = Children[i].DesiredSize.Width;
            if (current.Count > 0 && x + Spacing + w > width)
            {
                rows.Add((current, h));
                current = [];
                x = 0;
                h = 0;
            }
            x += (current.Count > 0 ? Spacing : 0) + w;
            h = Math.Max(h, Children[i].DesiredSize.Height);
            current.Add(i);
        }
        if (current.Count > 0) rows.Add((current, h));
        return rows;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var c in Children) c.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        var width = double.IsInfinity(availableSize.Width) ? Children.Sum(c => c.DesiredSize.Width + Spacing) : availableSize.Width;
        var rows = Rows(width);
        var height = rows.Sum(r => r.Height) + Math.Max(0, rows.Count - 1) * Spacing;
        return new Size(double.IsInfinity(availableSize.Width) ? width : availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double y = 0;
        foreach (var (items, height) in Rows(finalSize.Width))
        {
            var natural = items.Sum(i => Children[i].DesiredSize.Width) + (items.Count - 1) * Spacing;
            var extra = Math.Max(0, finalSize.Width - natural) / items.Count;
            double x = 0;
            foreach (var i in items)
            {
                var w = Children[i].DesiredSize.Width + extra;
                Children[i].Arrange(new Rect(x, y, w, height));
                x += w + Spacing;
            }
            y += height + Spacing;
        }
        return finalSize;
    }
}
