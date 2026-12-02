using Avalonia;
using Avalonia.Controls;

namespace Rynda.App.Controls;

/* Строка настройки «подпись слева, элемент справа»: если места хватает (подписи — не меньше MinLeading), элемент
   стоит справа; иначе уходит под подпись на всю ширину — подписи не рвутся посреди слова. Два дочерних элемента:
   первый — подпись, второй — элемент. Alwaysstacked = true — всегда друг под другом (масштаб интерфейса).
   В «друг под другом» панель получает псевдокласс :stacked — стиль растягивает сегменты на всю ширину. */
public class SplitRow : Panel
{
    public static readonly StyledProperty<double> MinLeadingProperty = AvaloniaProperty.Register<SplitRow, double>(nameof(MinLeading), 170);
    public static readonly StyledProperty<double> SpacingProperty = AvaloniaProperty.Register<SplitRow, double>(nameof(Spacing), 12);
    public static readonly StyledProperty<bool> AlwaysStackedProperty = AvaloniaProperty.Register<SplitRow, bool>(nameof(AlwaysStacked));

    bool stacked;

    static SplitRow()
    {
        AffectsMeasure<SplitRow>(MinLeadingProperty, SpacingProperty, AlwaysStackedProperty);
    }

    public double MinLeading { get => GetValue(MinLeadingProperty); set => SetValue(MinLeadingProperty, value); }
    public double Spacing { get => GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }
    public bool AlwaysStacked { get => GetValue(AlwaysStackedProperty); set => SetValue(AlwaysStackedProperty, value); }

    protected override Size MeasureOverride(Size available)
    {
        if (Children.Count < 2) return base.MeasureOverride(available);
        var lead = Children[0];
        var trail = Children[1];
        trail.Measure(new Size(double.PositiveInfinity, available.Height));
        var trailWidth = trail.DesiredSize.Width;
        var width = double.IsInfinity(available.Width) ? trailWidth + Spacing + MinLeading : available.Width;
        SetStacked(AlwaysStacked || width < trailWidth + Spacing + MinLeading);
        if (stacked)
        {
            lead.Measure(new Size(width, available.Height));
            trail.Measure(new Size(width, available.Height));
            return new Size(width, lead.DesiredSize.Height + Spacing - 2 + trail.DesiredSize.Height);
        }
        lead.Measure(new Size(width - trailWidth - Spacing, available.Height));
        return new Size(width, Math.Max(lead.DesiredSize.Height, trail.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size final)
    {
        if (Children.Count < 2) return base.ArrangeOverride(final);
        var lead = Children[0];
        var trail = Children[1];
        if (stacked)
        {
            lead.Arrange(new Rect(0, 0, final.Width, lead.DesiredSize.Height));
            trail.Arrange(new Rect(0, lead.DesiredSize.Height + Spacing - 2, final.Width, trail.DesiredSize.Height));
            return final;
        }
        var tw = trail.DesiredSize.Width;
        lead.Arrange(new Rect(0, (final.Height - lead.DesiredSize.Height) / 2, Math.Max(0, final.Width - tw - Spacing), lead.DesiredSize.Height));
        trail.Arrange(new Rect(final.Width - tw, (final.Height - trail.DesiredSize.Height) / 2, tw, trail.DesiredSize.Height));
        return final;
    }

    void SetStacked(bool value)
    {
        if (stacked == value) return;
        stacked = value;
        PseudoClasses.Set(":stacked", value);
    }
}
