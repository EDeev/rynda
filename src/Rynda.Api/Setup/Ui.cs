namespace Rynda.Api.Setup;

/* Мастер прервали или ввод закончился: дальше спрашивать не у кого */
public sealed class SetupStopped(string message) : Exception(message);

/* Разговор с человеком в терминале: вопросы с ответом по умолчанию, отметки "сделано" и "внимание" */
public sealed class Ui(TextReader input, TextWriter output, bool color, bool yes = false)
{
    string Paint(string code, string text) => color ? $"\e[{code}m{text}\e[0m" : text;

    public void Line(string text = "") => output.WriteLine(text);
    public void Step(int n, int of, string title) => output.WriteLine("\n" + Paint("1;33", Tr($"{n} из {of}. {title}")));
    public void Ok(string text) => output.WriteLine(Paint("32", "✓ ") + text);
    public void Warn(string text) => output.WriteLine(Paint("33", "! ") + text);
    public void Bad(string text) => output.WriteLine(Paint("31", "✗ ") + text);
    public void Note(string text) => output.WriteLine(Paint("2", "  " + text));
    public void Strong(string text) => output.WriteLine(Paint("1", text));
    /* То, что копируют: без отступов и цвета, чтобы в буфер не попало лишнее */
    public void Block(string text) => output.WriteLine("\n" + text.TrimEnd() + "\n");

    string Read()
    {
        output.Flush();
        return input.ReadLine()?.Trim() ?? throw new SetupStopped(Tr("Ввод закончился, установка не завершена. Продолжить: sudo rynda-setup"));
    }

    public bool Confirm(string question, bool byDefault = true)
    {
        /* Ответ по умолчанию - большая буква */
        var choice = byDefault ? Tr("Д/н") : Tr("д/Н");
        while (true)
        {
            output.Write($"{question} [{choice}] ");
            if (yes) { output.WriteLine(char.ToLowerInvariant(choice.First(char.IsUpper))); return byDefault; }
            switch (Read().ToLowerInvariant())
            {
                case "": return byDefault;
                case "д" or "да" or "y" or "yes": return true;
                case "н" or "нет" or "n" or "no": return false;
                default: output.WriteLine(Tr("Ответьте \"д\" или \"н\".")); break;
            }
        }
    }

    /* byDefault - то, что подставится по Enter; пусто - вопрос можно пропустить */
    public string Ask(string question, string byDefault = "")
    {
        output.Write(question + (byDefault.Length > 0 ? $" [{byDefault}]" : "") + ": ");
        if (yes) { output.WriteLine(byDefault); return byDefault; }
        return Read() is { Length: > 0 } typed ? typed : byDefault;
    }

    /* Ввод в терминале не показывается; из файла или канала читается обычной строкой */
    public string Secret(string question)
    {
        output.Write(question + ": ");
        if (yes || Console.IsInputRedirected) return Read();
        var typed = new System.Text.StringBuilder();
        while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
            if (key.Key == ConsoleKey.Backspace) typed.Length = Math.Max(0, typed.Length - 1);
            else if (!char.IsControl(key.KeyChar)) typed.Append(key.KeyChar);
        output.WriteLine();
        return typed.ToString();
    }
}
