using Avalonia;
using Avalonia.Media;

namespace Rynda.App.Controls;

/* Точка состояния с ободком (.sd / .st макета): ok — зелёная, warn — жёлтая, bad — красная, none — серая без ободка */
public class StatusDot : ThemedControl
{
    public static readonly StyledProperty<Level> LevelProperty = AvaloniaProperty.Register<StatusDot, Level>(nameof(Level), Level.Ok);
    public static readonly StyledProperty<double> SizeProperty = AvaloniaProperty.Register<StatusDot, double>(nameof(Size), 12);

    static StatusDot()
    {
        AffectsRender<StatusDot>(LevelProperty);
        AffectsMeasure<StatusDot>(SizeProperty);
    }

    public Level Level { get => GetValue(LevelProperty); set => SetValue(LevelProperty, value); }
    /* Диаметр самой точки; ободок рисуется снаружи (4 px), место под него в размер не входит */
    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    public override void Render(DrawingContext context)
    {
        var (fill, ring) = Level switch
        {
            Level.Warn => (Brush("Warn"), Brush("WarnRing")),
            Level.Bad => (Brush("Bad"), Brush("BadRing")),
            Level.None => (Brush("Mute"), null),
            _ => (Brush("Ok"), Brush("OkRing")),
        };
        var c = new Point(Size / 2, Size / 2);
        if (ring is not null) context.DrawEllipse(ring, null, c, Size / 2 + 4, Size / 2 + 4);
        context.DrawEllipse(fill, null, c, Size / 2, Size / 2);
    }
}
