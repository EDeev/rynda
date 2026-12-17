using Avalonia.Markup.Xaml;

namespace Rynda.App;

/* Текст в разметке: {l:Tr 'Серверы'}. Язык берётся при создании экрана: сменили - приложение создаёт экраны заново */
public sealed class TrExtension(string text) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => Tr(text);
}
