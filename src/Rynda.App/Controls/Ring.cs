using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;

namespace Rynda.App.Controls;

/* Кольцо значения (.ring макета): дорожка и дуга на 270° с круглыми концами, начало — внизу слева.
   Внутри по желанию число (Unbounded) с единицей и подпись:
     <c:Ring Width="148" Height="148" Value="{Binding Cpu}" Level="{Binding CpuLevel}" Text="6" Unit="%" Caption="процессор" />
   Размер — Width/Height; толщина — StrokeWidth в долях от 100 (9 в макете, 10 на компьютере). */
public class Ring : ValueControl
{
    public static readonly StyledProperty<double> StrokeWidthProperty = AvaloniaProperty.Register<Ring, double>(nameof(StrokeWidth), 9);
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<Ring, string?>(nameof(Text));
    public static readonly StyledProperty<string?> UnitProperty = AvaloniaProperty.Register<Ring, string?>(nameof(Unit));
    public static readonly StyledProperty<bool> ShowValueProperty = AvaloniaProperty.Register<Ring, bool>(nameof(ShowValue));
    public static readonly StyledProperty<string?> CaptionProperty = AvaloniaProperty.Register<Ring, string?>(nameof(Caption));

    readonly TextBlock number = new() { HorizontalAlignment = HorizontalAlignment.Center };
    readonly Run numberRun = new();
    readonly Run unitRun = new();
    readonly TextBlock caption = new() { HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center };
    readonly StackPanel content = new() { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };

    static Ring()
    {
        AffectsRender<Ring>(StrokeWidthProperty);
    }

    public Ring()
    {
        number.FontFamily = FontFamily.Parse("avares://Rynda.App/Assets/Fonts#Unbounded");
        number.FontWeight = FontWeight.Bold;
        number.Inlines = [numberRun, unitRun];
        unitRun.FontWeight = FontWeight.SemiBold;
        unitRun.BaselineAlignment = BaselineAlignment.Baseline;
        caption.FontWeight = FontWeight.SemiBold;
        content.Children.Add(number);
        content.Children.Add(caption);
        LogicalChildren.Add(content);
        VisualChildren.Add(content);
        ApplyText();
    }

    protected override void OnThemeChanged()
    {
        base.OnThemeChanged();
        ApplyText();
    }

    public double StrokeWidth { get => GetValue(StrokeWidthProperty); set => SetValue(StrokeWidthProperty, value); }
    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string? Unit { get => GetValue(UnitProperty); set => SetValue(UnitProperty, value); }
    /* В центре — само значение (целое, плавно идёт за дугой), а не готовый Text */
    public bool ShowValue { get => GetValue(ShowValueProperty); set => SetValue(ShowValueProperty, value); }
    public string? Caption { get => GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty || change.Property == UnitProperty || change.Property == CaptionProperty
            || change.Property == BoundsProperty
            || change.Property == ShowValueProperty || ShowValue && change.Property == DisplayValueProperty)
            ApplyText();
    }

    /* Размеры шрифтов — от размера кольца (в макете 148 px: число 38, единица 17, подпись 12) */
    void ApplyText()
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0) size = Math.Min(Width, Height) is var s and > 0 ? s : 148;
        var k = size / 148;
        number.FontSize = 38 * k;
        number.LetterSpacing = -0.04 * 38 * k;
        unitRun.FontSize = 17 * k;
        unitRun.BaselineAlignment = BaselineAlignment.Baseline;
        caption.FontSize = Math.Max(10, 12 * k);
        caption.Margin = new Thickness(0, 4 * k, 0, 0);
        var text = ShowValue ? (Value is null ? "—" : Math.Round(DisplayValue).ToString("0")) : Text;
        numberRun.Text = text;
        unitRun.Text = string.IsNullOrEmpty(text) || ShowValue && Value is null ? null : Unit;
        number.IsVisible = !string.IsNullOrEmpty(text);
        caption.Text = Caption;
        caption.IsVisible = !string.IsNullOrEmpty(Caption);
        caption.Foreground = Brush("Mute");
        number.Foreground = this.TryFindResource("Text", ActualThemeVariant, out var t) && t is IBrush tb ? tb : null;
        unitRun.Foreground = number.Foreground is { } f ? WithOpacity(f, 0.55) : null;
        content.Margin = new Thickness(0, 0, 0, 6 * k);   // чуть выше центра, как в макете
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        content.Measure(availableSize);
        var side = double.IsInfinity(availableSize.Width) ? 148 : availableSize.Width;
        return new Size(side, side);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        content.Arrange(new Rect(finalSize));
        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0) return;
        var stroke = StrokeWidth / 100 * size;
        var radius = 42.0 / 100 * size;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        const double start = 135;   // градусов от «трёх часов» по часовой — как rotate(135deg) макета

        var track = new Pen(WithOpacity(Brush("Surface4"), 0.65), stroke, lineCap: PenLineCap.Round);
        context.DrawGeometry(null, track, Arc(center, radius, start, 270));

        if (Value is null) return;
        var sweep = 270 * DisplayValue / 100;
        var fill = new Pen(ByLevel(Level, Accent), stroke, lineCap: PenLineCap.Round);
        context.DrawGeometry(null, fill, Arc(center, radius, start, Math.Max(sweep, 0.01)));
    }

    static StreamGeometry Arc(Point center, double radius, double startDeg, double sweepDeg)
    {
        static Point At(Point c, double r, double deg) =>
            new(c.X + r * Math.Cos(deg * Math.PI / 180), c.Y + r * Math.Sin(deg * Math.PI / 180));
        var geometry = new StreamGeometry();
        using var g = geometry.Open();
        g.BeginFigure(At(center, radius, startDeg), false);
        g.ArcTo(At(center, radius, startDeg + sweepDeg), new Size(radius, radius), 0, sweepDeg > 180,
            SweepDirection.Clockwise);
        g.EndFigure(false);
        return geometry;
    }
}
