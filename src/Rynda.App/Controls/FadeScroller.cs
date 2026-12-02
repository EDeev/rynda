using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;

namespace Rynda.App.Controls;

/* Горизонтальная прокрутка с затуханием краёв (.hsw макета): на краю, за которым ещё есть содержимое, появляется
   градиент от цвета фона (FadeBrush) к прозрачному; колесо мыши прокручивает по горизонтали.
     <c:FadeScroller FadeBrush="{DynamicResource Surface2}"> <StackPanel Orientation="Horizontal">…</StackPanel> </c:FadeScroller>
   Mask="True" — край не закрашивается цветом, а само содержимое растворяется в прозрачность (маска): так на карточке с
   градиентным фоном (сбой, предупреждение) затухание не зависит от цвета под ним.
   Шаблон — в Theme/Controls.axaml (внизу), здесь только поведение. */
public class FadeScroller : ContentControl
{
    public static readonly StyledProperty<IBrush?> FadeBrushProperty = AvaloniaProperty.Register<FadeScroller, IBrush?>(nameof(FadeBrush));

    public static readonly StyledProperty<bool> MaskProperty = AvaloniaProperty.Register<FadeScroller, bool>(nameof(Mask));

    const double FadeWidth = 28;

    ScrollViewer? scroll;
    Border? left, right;

    /* Цвет фона под прокруткой; по умолчанию — фон экрана */
    public IBrush? FadeBrush { get => GetValue(FadeBrushProperty); set => SetValue(FadeBrushProperty, value); }

    public bool Mask { get => GetValue(MaskProperty); set => SetValue(MaskProperty, value); }

    protected override Type StyleKeyOverride => typeof(FadeScroller);

    public FadeScroller()
    {
        // Жест пальцем остаётся здесь: дойдя до конца строки, он не должен листать то, что снаружи (карусель карточек)
        AddHandler(ScrollGestureEvent, (_, e) => e.Handled = true, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(ScrollGestureEndedEvent, (_, e) => e.Handled = true, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (scroll is not null)
        {
            scroll.ScrollChanged -= OnScrollChanged;
            scroll.PointerWheelChanged -= OnWheel;
        }
        scroll = e.NameScope.Find<ScrollViewer>("PART_Scroll");
        left = e.NameScope.Find<Border>("PART_Left");
        right = e.NameScope.Find<Border>("PART_Right");
        if (scroll is null) return;
        scroll.ScrollChanged += OnScrollChanged;
        scroll.PointerWheelChanged += OnWheel;
        UpdateFades();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FadeBrushProperty) UpdateGradients();
        else if (change.Property == MaskProperty) UpdateFades();
    }

    void OnScrollChanged(object? sender, ScrollChangedEventArgs e) => UpdateFades();

    void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (scroll is null || scroll.Extent.Width <= scroll.Viewport.Width) return;
        // Колесо крутит по горизонтали; тачпад с горизонтальной прокруткой Avalonia обрабатывает сама
        if (e.Delta.Y == 0) return;
        var x = Math.Clamp(scroll.Offset.X - e.Delta.Y * 48, 0, scroll.Extent.Width - scroll.Viewport.Width);
        scroll.Offset = new Vector(x, scroll.Offset.Y);
        e.Handled = true;
    }

    void UpdateFades()
    {
        if (scroll is null || left is null || right is null) return;
        var more = scroll.Offset.X > 1;
        var less = scroll.Offset.X < scroll.Extent.Width - scroll.Viewport.Width - 1;
        if (Mask)
        {
            left.Opacity = right.Opacity = 0;
            scroll.OpacityMask = more || less ? MaskBrush(more, less, scroll.Bounds.Width) : null;
            return;
        }
        scroll.OpacityMask = null;
        UpdateGradients();
        left.Opacity = more ? 1 : 0;
        right.Opacity = less ? 1 : 0;
    }

    /* Маска: непрозрачно посередине, к краю, за которым есть ещё содержимое, — в ноль */
    static LinearGradientBrush MaskBrush(bool left, bool right, double width)
    {
        var edge = width > FadeWidth * 2 ? FadeWidth / width : 0.25;
        var stops = new GradientStops();
        stops.Add(new GradientStop(left ? Colors.Transparent : Colors.Black, 0));
        stops.Add(new GradientStop(Colors.Black, left ? edge : 0));
        stops.Add(new GradientStop(Colors.Black, right ? 1 - edge : 1));
        stops.Add(new GradientStop(right ? Colors.Transparent : Colors.Black, 1));
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops = stops,
        };
    }

    void UpdateGradients()
    {
        if (left is null || right is null) return;
        var color = (FadeBrush as ISolidColorBrush)?.Color ?? Colors.Transparent;
        var clear = Color.FromArgb(0, color.R, color.G, color.B);
        left.Background = Gradient(color, clear);
        right.Background = Gradient(clear, color);
    }

    static LinearGradientBrush Gradient(Color from, Color to) => new()
    {
        StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
        GradientStops = [new GradientStop(from, 0), new GradientStop(to, 1)],
    };
}
