using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace Rynda.App.Controls;

/* Буква-аватар ссылки: подложка и буква одного оттенка (Hue, 0…360), светлее в светлой теме и приглушённее в тёмной
   (hsl(h 60% 86%) / hsl(h 65% 28%) и hsl(h 30% 26%) / hsl(h 80% 84%) макета) */
public class HueAvatar : Border
{
    public static readonly StyledProperty<double> HueProperty = AvaloniaProperty.Register<HueAvatar, double>(nameof(Hue));
    public static readonly StyledProperty<string?> LetterProperty = AvaloniaProperty.Register<HueAvatar, string?>(nameof(Letter));

    readonly TextBlock label = new()
    {
        FontSize = 18, FontWeight = FontWeight.ExtraBold,
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
    };

    public HueAvatar()
    {
        Width = Height = 46;
        CornerRadius = new CornerRadius(16);
        Child = label;
        ActualThemeVariantChanged += (_, _) => Apply();
    }

    public double Hue { get => GetValue(HueProperty); set => SetValue(HueProperty, value); }
    public string? Letter { get => GetValue(LetterProperty); set => SetValue(LetterProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == HueProperty || change.Property == LetterProperty) Apply();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Apply();
    }

    void Apply()
    {
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        Background = new SolidColorBrush(new HslColor(1, Hue, dark ? 0.30 : 0.60, dark ? 0.26 : 0.86).ToRgb());
        label.Foreground = new SolidColorBrush(new HslColor(1, Hue, dark ? 0.80 : 0.65, dark ? 0.84 : 0.28).ToRgb());
        label.Text = Letter;
    }
}
