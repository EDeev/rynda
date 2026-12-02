using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace Rynda.App.Controls;

/* Состояние одних суток на ленте доступности */
public enum DayState { Ok, Warn, Bad, None }

/* Столбики по дням (.dbars макета): обычно 30 штук, цвет — ok/warn/bad/нет данных. Подсказка по наведению — из Labels
   (по одной на столбик). Large — крупная лента для карточки сервиса: выше, шире просвет, столбик под курсором
   подсвечивается, остальные тускнеют.
     <c:DowntimeBars Days="{Binding Days}" Labels="{Binding DayLabels}" /> */
public class DowntimeBars : ThemedControl
{
    public static readonly StyledProperty<IReadOnlyList<DayState>?> DaysProperty =
        AvaloniaProperty.Register<DowntimeBars, IReadOnlyList<DayState>?>(nameof(Days));
    public static readonly StyledProperty<IReadOnlyList<string>?> LabelsProperty =
        AvaloniaProperty.Register<DowntimeBars, IReadOnlyList<string>?>(nameof(Labels));
    public static readonly StyledProperty<bool> LargeProperty = AvaloniaProperty.Register<DowntimeBars, bool>(nameof(Large));

    int hover = -1;

    static DowntimeBars()
    {
        AffectsRender<DowntimeBars>(DaysProperty, LargeProperty);
        AffectsMeasure<DowntimeBars>(LargeProperty);
    }

    public IReadOnlyList<DayState>? Days { get => GetValue(DaysProperty); set => SetValue(DaysProperty, value); }
    public IReadOnlyList<string>? Labels { get => GetValue(LabelsProperty); set => SetValue(LabelsProperty, value); }
    public bool Large { get => GetValue(LargeProperty); set => SetValue(LargeProperty, value); }

    double Gap => Large ? 3 : 2;
    double Radius => Large ? 6 : 3;

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 200 : availableSize.Width, Large ? 92 : 24);

    int IndexAt(double x)
    {
        var n = Days?.Count ?? 0;
        if (n == 0 || Bounds.Width <= 0) return -1;
        var w = (Bounds.Width - Gap * (n - 1)) / n + Gap;
        var i = (int)(x / w);
        return i >= 0 && i < n ? i : -1;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var i = IndexAt(e.GetPosition(this).X);
        if (i == hover) return;
        hover = i;
        ToolTip.SetTip(this, i >= 0 && Labels is { } l && i < l.Count ? l[i] : null);
        if (Large) InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        hover = -1;
        if (Large) InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));   // чтобы ловить мышь между столбиками
        if (Days is not { Count: > 0 } days) return;
        var n = days.Count;
        var w = (Bounds.Width - Gap * (n - 1)) / n;
        if (w <= 0) return;
        for (var i = 0; i < n; i++)
        {
            var brush = Brush(days[i] switch { DayState.Warn => "UptimeWarn", DayState.Bad => "UptimeBad", DayState.None => "UptimeNone", _ => "UptimeOk" });
            var rect = new Rect(i * (w + Gap), 0, w, Bounds.Height);
            if (Large)
            {
                if (hover >= 0 && hover != i) brush = WithOpacity(brush, 0.55);
                if (hover == i) rect = rect.Inflate(new Thickness(0, Bounds.Height * 0.03));   // scaleY(1.06)
            }
            context.DrawRectangle(brush, null, rect, Radius, Radius);
        }
    }
}
