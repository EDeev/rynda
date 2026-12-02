using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Rynda.App.Controls;

/* Значок макета: контурный, сетка 24×24, линия 2, круглые концы. Цвет — от родителя (как у текста), поэтому в кнопке
   значок красится вместе с её Foreground.
     <c:Icon Kind="Bell" Size="22" />      — по имени: ресурс Icon.Bell из Theme/Icons.axaml
     <c:Icon Data="{StaticResource Icon.Bell}" />  — или геометрией напрямую */
public class Icon : ThemedControl
{
    public static readonly StyledProperty<Geometry?> DataProperty = AvaloniaProperty.Register<Icon, Geometry?>(nameof(Data));
    public static readonly StyledProperty<string?> KindProperty = AvaloniaProperty.Register<Icon, string?>(nameof(Kind));
    public static readonly StyledProperty<double> SizeProperty = AvaloniaProperty.Register<Icon, double>(nameof(Size), 24);

    static Icon()
    {
        AffectsRender<Icon>(DataProperty);
        AffectsMeasure<Icon>(SizeProperty);
    }

    public Geometry? Data { get => GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public string? Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LoadKind();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextElement.ForegroundProperty) InvalidateVisual();
        else if (change.Property == KindProperty && VisualRoot is not null) LoadKind();
    }

    void LoadKind()
    {
        if (Kind is { } k && this.TryFindResource("Icon." + k, out var g) && g is Geometry geometry) Data = geometry;
    }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    public override void Render(DrawingContext context)
    {
        if (Data is not { } geometry) return;
        var brush = GetValue(TextElement.ForegroundProperty) ?? Brushes.Gray;
        var scale = Size / 24;
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
            context.DrawGeometry(null, new Pen(brush, 2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
    }
}
