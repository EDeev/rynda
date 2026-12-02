using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;

namespace Rynda.App.Controls;

/* Основа «кольца» и «полоски»: значение 0…100, уровень (цвет) и плавный переход к новому значению.
   Рисуется DisplayValue — оно догоняет Value переходом (0,75 с, кривая макета). Как не прыгать от нуля:
   контрол помнит последнее значение по MemoryKey; новый контрол с тем же ключом стартует с него, а не с нуля —
   от нуля показывается только самое первое значение. */
public abstract class ValueControl : ThemedControl
{
    public static readonly StyledProperty<double?> ValueProperty = AvaloniaProperty.Register<ValueControl, double?>(nameof(Value));
    public static readonly StyledProperty<Level> LevelProperty = AvaloniaProperty.Register<ValueControl, Level>(nameof(Level));
    public static readonly StyledProperty<string> AccentProperty = AvaloniaProperty.Register<ValueControl, string>(nameof(Accent), "ChartCpu");
    public static readonly StyledProperty<string?> MemoryKeyProperty = AvaloniaProperty.Register<ValueControl, string?>(nameof(MemoryKey));
    public static readonly StyledProperty<double> DisplayValueProperty = AvaloniaProperty.Register<ValueControl, double>(nameof(DisplayValue));

    static ValueControl()
    {
        AffectsRender<ValueControl>(LevelProperty, AccentProperty, DisplayValueProperty);
    }

    /* Значение в процентах; null — данных нет (рисуется только дорожка) */
    public double? Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    /* Цвет заливки: ok/none — собственный (Accent), warn и bad — предупредительные */
    public Level Level { get => GetValue(LevelProperty); set => SetValue(LevelProperty, value); }
    /* Имя кисти темы для обычного состояния: ChartCpu, ChartRam, ChartDisk, ChartLoad */
    public string Accent { get => GetValue(AccentProperty); set => SetValue(AccentProperty, value); }
    /* Ключ памяти значения: один и тот же у «того же» кольца при перерисовках (например, "dorm:cpu") */
    public string? MemoryKey { get => GetValue(MemoryKeyProperty); set => SetValue(MemoryKeyProperty, value); }
    protected double DisplayValue { get => GetValue(DisplayValueProperty); set => SetValue(DisplayValueProperty, value); }

    protected static double Clamp(double? v) => Math.Clamp(v ?? 0, 0, 100);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        var target = Clamp(Value);
        if (Motion.Reduced || Value is null)
        {
            Transitions = null;
            DisplayValue = target;
            return;
        }
        // Старт — с последнего показанного значения (или с нуля при самом первом показе), затем переход к текущему
        Transitions = null;
        DisplayValue = ValueMemory.Get(MemoryKey) ?? 0;
        Transitions =
        [
            new DoubleTransition { Property = DisplayValueProperty, Duration = TimeSpan.FromMilliseconds(750), Easing = new SplineEasing(0.2, 0.9, 0.25, 1) },
        ];
        DisplayValue = target;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty)
        {
            if (Value is { } v) ValueMemory.Set(MemoryKey, Clamp(v));
            if (IsLoaded || Motion.Reduced) DisplayValue = Clamp(Value);
        }
    }
}
