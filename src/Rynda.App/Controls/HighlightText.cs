using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Rynda.App.Controls;

/* Текст с подсветкой совпадения с запросом (<mark> макета): найденный кусок — жирнее, на подложке цвета акцента.
     <c:HighlightText Text="{Binding Title}" Query="{Binding Query}" /> */
public class HighlightText : TextBlock
{
    public static readonly StyledProperty<string?> ValueProperty = AvaloniaProperty.Register<HighlightText, string?>(nameof(Value));
    public static readonly StyledProperty<string?> QueryProperty = AvaloniaProperty.Register<HighlightText, string?>(nameof(Query));

    public string? Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public string? Query { get => GetValue(QueryProperty); set => SetValue(QueryProperty, value); }

    protected override Type StyleKeyOverride => typeof(TextBlock);

    public HighlightText() => ActualThemeVariantChanged += (_, _) => Rebuild();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == QueryProperty) Rebuild();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Rebuild();
    }

    void Rebuild()
    {
        var text = Value ?? "";
        var q = Query?.Trim() ?? "";
        Inlines ??= [];
        Inlines.Clear();
        var i = q.Length == 0 ? -1 : text.IndexOf(q, StringComparison.CurrentCultureIgnoreCase);
        if (i < 0)
        {
            Inlines.Add(new Run(text));
            return;
        }
        IBrush? mark = this.TryFindResource("PrimaryHighlight", ActualThemeVariant, out var b) ? b as IBrush : null;
        if (i > 0) Inlines.Add(new Run(text[..i]));
        Inlines.Add(new Run(text.Substring(i, q.Length)) { FontWeight = FontWeight.ExtraBold, Background = mark });
        if (i + q.Length < text.Length) Inlines.Add(new Run(text[(i + q.Length)..]));
    }
}
