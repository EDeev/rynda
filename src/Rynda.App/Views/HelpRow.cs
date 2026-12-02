namespace Rynda.App.Views;

/* Строка справки: клавиши (или команда) и пояснение */
public sealed record HelpRow(IReadOnlyList<string> Keys, string Text);
