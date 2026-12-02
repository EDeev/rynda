using Avalonia;
using Avalonia.Controls;

namespace Rynda.App.Controls;

/* Две колонки одинаковой ширины; нечётный последний элемент занимает всю строку (плитки показателей на экране «Сервер»).
   Высота строки — по самому высокому элементу в ней. */
public class TwoColumnPanel : Panel
{
    public static readonly StyledProperty<double> SpacingProperty = AvaloniaProperty.Register<TwoColumnPanel, double>(nameof(Spacing), 10);

    static TwoColumnPanel() => AffectsMeasure<TwoColumnPanel>(SpacingProperty);

    public double Spacing { get => GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }

    IEnumerable<Control> Shown => Children.Where(c => c.IsVisible);

    protected override Size MeasureOverride(Size availableSize)
    {
        var shown = Shown.ToList();
        var half = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : (availableSize.Width - Spacing) / 2;
        double height = 0, width = 0;
        for (var i = 0; i < shown.Count; i += 2)
        {
            var single = i == shown.Count - 1;
            var w = single ? availableSize.Width : half;
            shown[i].Measure(new Size(w, double.PositiveInfinity));
            var row = shown[i].DesiredSize.Height;
            if (!single)
            {
                shown[i + 1].Measure(new Size(half, double.PositiveInfinity));
                row = Math.Max(row, shown[i + 1].DesiredSize.Height);
            }
            height += row + (i > 0 ? Spacing : 0);
            width = Math.Max(width, single ? shown[i].DesiredSize.Width : shown[i].DesiredSize.Width * 2 + Spacing);
        }
        return new Size(double.IsInfinity(availableSize.Width) ? width : availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var shown = Shown.ToList();
        var half = (finalSize.Width - Spacing) / 2;
        double y = 0;
        for (var i = 0; i < shown.Count; i += 2)
        {
            var single = i == shown.Count - 1;
            var row = shown[i].DesiredSize.Height;
            if (!single) row = Math.Max(row, shown[i + 1].DesiredSize.Height);
            shown[i].Arrange(new Rect(0, y, single ? finalSize.Width : half, row));
            if (!single) shown[i + 1].Arrange(new Rect(half + Spacing, y, half, row));
            y += row + Spacing;
        }
        return finalSize;
    }
}
