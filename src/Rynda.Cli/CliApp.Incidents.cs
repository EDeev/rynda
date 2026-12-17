using System.CommandLine;
using System.Globalization;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Cli;

public static partial class CliApp
{
    static readonly string[] IncidentDateFormats =
    [
        "yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
        "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
    ];

    static void AddIncidentCommands(RootCommand root, Option<bool> json, TextWriter o, TextWriter e,
        CliEnvironment env, Func<ParseResult, Session> openSession)
    {
        var since = IncidentDate("--since", Tr("Начало периода включительно"));
        var until = IncidentDate("--until", Tr("Конец периода, граница исключается"));
        var server = new Option<string?>("--server") { Description = Tr("Код сервера, например web") };
        server.Validators.Add(r =>
        {
            if (!ServerCodes.IsValid(r.GetValue(server))) r.AddError(Tr("Укажите код сервера строчными латинскими буквами и цифрами. Допустимы _ и -."));
        });
        var service = new Option<string?>("--service") { Description = Tr("Точное имя сервиса") };
        service.Validators.Add(r =>
        {
            if (r.GetValue(service)?.Trim() is not { Length: >= 1 and <= 2048 } name || name.Any(char.IsControl))
                r.AddError(Tr("Укажите имя сервиса длиной от 1 до 2048 знаков без управляющих символов."));
        });
        var open = new Option<bool>("--open") { Description = Tr("Только инциденты без подтверждённого восстановления") };
        var command = new Command("incidents", Tr("История инцидентов")) { since, until, server, service, open };
        command.Validators.Add(r =>
        {
            // Проверка символов уже сообщает, если аргумент даты пропущен или некорректен.
            if (r.GetResult(since)?.Tokens is not { Count: 1 } sinceTokens || r.GetResult(until)?.Tokens is not { Count: 1 } untilTokens
                || ParseIncidentDate(sinceTokens[0].Value) is not { } start || ParseIncidentDate(untilTokens[0].Value) is not { } end) return;
            if (start >= end) r.AddError(Tr("Начало периода должно быть раньше конца."));
            else if (end - start > TimeSpan.FromDays(90)) r.AddError(Tr("Период истории не может превышать 90 дней."));
        });
        var id = new Argument<long>("id") { Description = Tr("Номер инцидента из списка") };
        id.Validators.Add(r =>
        {
            if (r.Tokens.Count == 1 && (!long.TryParse(r.Tokens[0].Value, CultureInfo.InvariantCulture, out var value) || value <= 0))
                r.AddError(Tr("Номер инцидента должен быть положительным целым числом."));
        });
        var show = new Command("show", Tr("Карточка инцидента и ход событий")) { id };
        command.Subcommands.Add(show);
        root.Subcommands.Add(command);

        Func<ParseResult, CancellationToken, Task<int>> Read<T>(
            Func<IncidentsSource, ParseResult, CancellationToken, Task<(Fetched<T> Data, string? OfflineReason)>> load,
            Action<TextWriter, Fetched<T>, string?, CliEnvironment> showHuman) => (p, ct) => Guard(e, changes: false, async () =>
        {
            using var s = openSession(p);
            var (data, reason) = await load(new IncidentsSource(s.Api, s.Cache), p, ct);
            if (p.GetValue(json)) Json(o, data, reason);
            else showHuman(o, data, reason, env);
            Warn(e, s);
            return data.Origin == DataOrigin.Live ? Ok : Stale;
        });

        command.SetAction(Read((source, p, ct) => source.ListAsync(new(
            ParseIncidentDate(p.GetValue(since)), ParseIncidentDate(p.GetValue(until)), p.GetValue(server), p.GetValue(service),
            p.GetResult(open) is { Implicit: false } ? p.GetValue(open) : null), ct), Format.Incidents));
        show.SetAction(Read((source, p, ct) => source.DetailAsync(p.GetValue(id), ct), Format.Incident));
    }

    static Option<string?> IncidentDate(string flag, string description)
    {
        var option = new Option<string?>(flag)
        {
            Description = Tr($"{description} (ГГГГ-ММ-ДД по UTC или RFC 3339 с часовым поясом)"),
        };
        option.Validators.Add(r =>
        {
            if (ParseIncidentDate(r.GetValue(option)) is null)
                r.AddError(Tr($"Для {flag} укажите дату ГГГГ-ММ-ДД или время RFC 3339 с часовым поясом."));
        });
        return option;
    }

    static DateTimeOffset? ParseIncidentDate(string? text) => DateTimeOffset.TryParseExact(text, IncidentDateFormats,
        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant) ? instant : null;
}
