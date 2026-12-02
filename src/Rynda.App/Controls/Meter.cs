using Avalonia;
using Avalonia.Media;

namespace Rynda.App.Controls;

/* Тонкая полоска значения (.bar .tr макета): дорожка и заливка со скруглением, цвет по уровню, ширина меняется плавно.
     <c:Meter Value="{Binding Ram}" Level="{Binding RamLevel}" Accent="ChartRam" />
   Высота — Height (10 в макете, 8 в карточке показателя) */
public class Meter : ValueControl
{
    public Meter()
    {
        Height = 10;
        MinWidth = 20;
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;
        var radius = h / 2;
        context.DrawRectangle(WithOpacity(Brush("Surface4"), 0.9), null, new Rect(0, 0, w, h), radius, radius);
        if (Value is null) return;
        var filled = w * DisplayValue / 100;
        if (filled <= 0) return;
        // Заливка не уже собственной высоты: иначе в самом начале она превращалась бы в «щепотку»
        filled = Math.Max(filled, h);
        context.DrawRectangle(ByLevel(Level, Accent), null, new Rect(0, 0, filled, h), radius, radius);
    }
}
