using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace Rynda.App.Controls;

/* Основа контролов, которые рисуют себя сами: достаёт кисти темы по имени и перерисовывается при смене темы */
public abstract class ThemedControl : Control
{
    protected IBrush Brush(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out var v) && v is IBrush b ? b : Brushes.Magenta;

    protected static IBrush WithOpacity(IBrush brush, double opacity) =>
        brush is ISolidColorBrush s ? new SolidColorBrush(s.Color, opacity) : brush;

    protected ThemedControl() => ActualThemeVariantChanged += (_, _) => OnThemeChanged();

    protected virtual void OnThemeChanged() => InvalidateVisual();

    /* Цвет по уровню: ok/warn/bad; None — собственный цвет контрола */
    protected IBrush ByLevel(Level level, string normal) => level switch
    {
        Level.Warn => Brush("Warn"),
        Level.Bad => Brush("Bad"),
        _ => Brush(normal),
    };
}
