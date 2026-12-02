using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;

namespace Rynda.App.Controls;

/* Число, которое плавно идёт к новому значению (setNum макета): «62 %», «0,05». Как и у кольца с полоской, контрол помнит
   последнее показанное значение по MemoryKey — после перерисовки стартует с него, а не с нуля.
     <c:NumberText Value="{Binding Ram}" Suffix=" %" MemoryKey="dorm:ram" />
   Нет значения (null) — прочерк. */
public class NumberText : TextBlock
{
    public static readonly StyledProperty<double?> ValueProperty = AvaloniaProperty.Register<NumberText, double?>(nameof(Value));
    public static readonly StyledProperty<int> DecimalsProperty = AvaloniaProperty.Register<NumberText, int>(nameof(Decimals));
    public static readonly StyledProperty<string?> SuffixProperty = AvaloniaProperty.Register<NumberText, string?>(nameof(Suffix));
    public static readonly StyledProperty<string?> MemoryKeyProperty = AvaloniaProperty.Register<NumberText, string?>(nameof(MemoryKey));
    public static readonly StyledProperty<double> DisplayValueProperty = AvaloniaProperty.Register<NumberText, double>(nameof(DisplayValue));

    protected override Type StyleKeyOverride => typeof(TextBlock);

    public double? Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public int Decimals { get => GetValue(DecimalsProperty); set => SetValue(DecimalsProperty, value); }
    public string? Suffix { get => GetValue(SuffixProperty); set => SetValue(SuffixProperty, value); }
    public string? MemoryKey { get => GetValue(MemoryKeyProperty); set => SetValue(MemoryKeyProperty, value); }
    double DisplayValue { get => GetValue(DisplayValueProperty); set => SetValue(DisplayValueProperty, value); }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Motion.Reduced || Value is null)
        {
            Transitions = null;
            DisplayValue = Value ?? 0;
            Refresh();
            return;
        }
        Transitions = null;
        DisplayValue = ValueMemory.Get(MemoryKey) ?? 0;
        Transitions = [new DoubleTransition { Property = DisplayValueProperty, Duration = TimeSpan.FromMilliseconds(700), Easing = new SplineEasing(0.2, 0.9, 0.25, 1) }];
        DisplayValue = Value.Value;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty)
        {
            if (Value is { } v) ValueMemory.Set(MemoryKey, v);
            if (IsLoaded || Motion.Reduced) DisplayValue = Value ?? 0;
            Refresh();
        }
        else if (change.Property == DisplayValueProperty || change.Property == DecimalsProperty || change.Property == SuffixProperty)
            Refresh();
    }

    void Refresh() =>
        Text = Value is null ? "—" : Rynda.App.ViewModels.ServerText.Number(DisplayValue, Decimals) + Suffix;
}
