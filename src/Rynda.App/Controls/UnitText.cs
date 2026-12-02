using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;

namespace Rynda.App.Controls;

/* Число с единицами («2 д 20 ч», «140 мс»): цифры обычного размера, единицы — мельче и бледнее (<small> макета).
   Свойство Value — готовая строка; единицей считаются подряд идущие буквы. */
public partial class UnitText : TextBlock
{
    public static readonly StyledProperty<string?> ValueProperty = AvaloniaProperty.Register<UnitText, string?>(nameof(Value));
    public static readonly StyledProperty<double> UnitSizeProperty = AvaloniaProperty.Register<UnitText, double>(nameof(UnitSize), 14);

    public string? Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double UnitSize { get => GetValue(UnitSizeProperty); set => SetValue(UnitSizeProperty, value); }

    protected override Type StyleKeyOverride => typeof(TextBlock);

    [GeneratedRegex(@"[\p{L}]+")] private static partial Regex Letters();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == UnitSizeProperty || change.Property == ForegroundProperty) Rebuild();
    }

    void Rebuild()
    {
        Inlines?.Clear();
        var text = Value ?? "";
        Inlines ??= [];
        var fg = Foreground as Avalonia.Media.ISolidColorBrush;
        var pale = fg is null ? null : new Avalonia.Media.SolidColorBrush(fg.Color, fg.Opacity * 0.6);
        var pos = 0;
        foreach (Match m in Letters().Matches(text))
        {
            if (m.Index > pos) Inlines.Add(new Run(text[pos..m.Index]));
            Inlines.Add(new Run(m.Value) { FontSize = UnitSize, FontWeight = Avalonia.Media.FontWeight.Medium, Foreground = pale });
            pos = m.Index + m.Length;
        }
        if (pos < text.Length) Inlines.Add(new Run(text[pos..]));
    }
}
