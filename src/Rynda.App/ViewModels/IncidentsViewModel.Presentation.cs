using CommunityToolkit.Mvvm.ComponentModel;
using Rynda.App.Services;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.ViewModels;

public partial class IncidentsViewModel
{
    public IReadOnlyList<string> Periods { get; } = [Tr("7 дней"), Tr("30 дней"), Tr("90 дней")];

    [ObservableProperty]
    public partial int PeriodIndex { get; set; }

    [ObservableProperty]
    public partial string? ServerFilter { get; set; }

    [ObservableProperty]
    public partial string? ServiceFilter { get; set; }

    [ObservableProperty]
    public partial bool OnlyOpen { get; set; }

    public string BackLabel => IsShowingDetail ? Tr("‹ К списку") : Tr("‹ Назад");
    public string Heading => IsShowingDetail ? Detail is { } detail ? Tr($"Инцидент #{detail.Incident.Id}") : Tr("Инцидент")
        : Tr("История инцидентов");
    public bool IsEmpty => List is { Incidents.Count: 0 };
    public bool HasDetail => Detail is not null;
    public bool HasMessage => !string.IsNullOrWhiteSpace(Message);
    public bool HasCacheLabel => CachedAt is not null;
    public string? CacheLabel => CachedAt is { } at ? Tr($"Сохранённые данные от {Moment(at)}") : null;

    public IncidentCard? Card => Detail?.Incident is { } item
        ? new(Target(item), Scope(item), State(item.State), Tr($"Интервал · {Interval(item)}"),
            item.DurationSeconds is { } duration ? Tr($"Подтверждённый простой · {Duration(duration)}") : Tr("Точный простой неизвестен."),
            Tr($"Повторов · {item.Repeats}"),
            item.State == "resolved" && item.ResolvedAt is null && item.ConfirmedAt is { } confirmation
                ? Tr($"Восстановление подтверждено к {Moment(confirmation)}. Точное время неизвестно.") : null)
        : null;

    public IReadOnlyList<IncidentHistoryLine> ListLines => List is { } list
        ? list.Incidents.Select(item => new IncidentHistoryLine(item.StartedAt, item.Id,
            $"{State(item.State)} · {Target(item)}",
            string.Join(" · ", new[] { item.Server, Interval(item),
                item.DurationSeconds is { } duration && item.State == "resolved" ? Duration(duration) : null,
                item.Repeats > 0 ? Tr($"повторов {item.Repeats}") : null }.Where(x => !string.IsNullOrWhiteSpace(x)))))
            .Concat(Gaps(list.Coverage)).OrderByDescending(item => item.At).ToArray()
        : [];

    public IReadOnlyList<IncidentHistoryLine> TimelineLines => Detail is { } card
        ? card.Timeline.Select(step => new IncidentHistoryLine(step.At, null,
            $"{Moment(step.At)} · {Step(step)}",
            string.Join(" · ", new[] { step.Rule, step.Summary }.Where(text => !string.IsNullOrWhiteSpace(text)))))
            .Concat(Gaps(card.Coverage)).OrderBy(item => item.At).ToArray()
        : [];

    public Task ApplyFiltersAsync()
    {
        if (!IsOpen || IsShowingDetail) return Task.CompletedTask;
        // Для 7 дней используются серверные умолчания. Длинные периоды привязаны
        // к календарному дню, чтобы повторный запрос мог использовать тот же кеш.
        var days = PeriodIndex switch { 1 => 30, 2 => 90, _ => 7 };
        DateTimeOffset? since = days == 7 ? null
            : new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).AddDays(1 - days);
        return FilterAsync(new(Since: since, Server: Clean(ServerFilter), Service: Clean(ServiceFilter),
            Open: OnlyOpen ? true : null));
    }

    static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    static IEnumerable<IncidentHistoryLine> Gaps(IncidentCoverage coverage) => coverage.Gaps.Select(gap =>
        new IncidentHistoryLine(gap.From, null, Tr($"Нет данных с {Range(gap.From, gap.To, Tr(" по "))}"), null));

    static string Target(IncidentSummary item) => Clean(item.Service) ?? item.Title;
    static string? Scope(IncidentSummary item) => Clean(item.Server) is { } server ? Tr($"Сервер · {server}") : null;
    static string State(string state) => state switch
    {
        "open" => Tr("Не работает"),
        "resolved" => Tr("Восстановлен"),
        _ => Tr("Состояние неизвестно")
    };

    static string Step(IncidentTimelineEvent step) => step.Status switch
    {
        "firing" when step.IsRepeat => Tr("Сбой повторился"),
        "firing" => Tr("Алерт сработал"),
        "resolved" when step.TimeKnown => Tr("Восстановлен"),
        "resolved" => Tr("Восстановление подтверждено"),
        _ => step.Status
    };

    static string Interval(IncidentSummary item)
    {
        var end = item.ResolvedAt ?? item.ConfirmedAt ?? item.LastObservedAt;
        if (item.State == "open" || end is not { } until || until <= item.StartedAt)
            return Tr($"с {Moment(item.StartedAt)}");
        return Range(item.StartedAt, until, "–");
    }

    static string Range(DateTimeOffset from, DateTimeOffset to, string separator)
    {
        var seconds = Moment(from) == Moment(to);
        return Moment(from, seconds) + separator + Moment(to, seconds);
    }

    static string Moment(DateTimeOffset at, bool seconds = false)
    {
        var local = LocalClock.At(at);
        var time = seconds ? "HH:mm:ss" : "HH:mm";
        return local.ToString(local.Date == DateTime.Today ? time : IsEnglish ? $"d MMM {time}" : $"dd.MM {time}", IsEnglish ? Culture : System.Globalization.CultureInfo.CurrentCulture);
    }

    static string Duration(long seconds) => seconds switch
    {
        < 60 => Tr($"{seconds} с"),
        < 3600 => Tr($"{seconds / 60} мин"),
        < 24 * 3600 => Tr($"{seconds / 3600} ч {seconds % 3600 / 60} мин"),
        _ => Tr($"{seconds / 86400} д {seconds % 86400 / 3600} ч")
    };
}

public sealed record IncidentHistoryLine(DateTimeOffset At, long? IncidentId, string Title, string? Secondary)
{
    public bool CanOpen => IncidentId is not null;
    public bool HasSecondary => Secondary is not null;
}

public sealed record IncidentCard(string Target, string? Scope, string State, string Interval,
    string Downtime, string Repeats, string? Recovery)
{
    public bool HasScope => Scope is not null;
    public bool HasRecovery => Recovery is not null;
}
