using Microsoft.Extensions.DependencyInjection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rynda.App.Services;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.ViewModels;

/* Пункт сегментного переключателя: подпись может меняться («Сейчас · 2»), значение — своё */
public sealed partial class SegItem(string label, int value = 0) : ObservableObject
{
    [ObservableProperty]
    public partial string Label { get; set; } = label;

    public int Value { get; } = value;
}

/* Вариант выбора в форме: ключ и подпись */
public sealed record Choice(string Key, string Label);

/* Активный алерт для карточки: значок и цвет по важности, чипы со сведениями одной строкой */
public sealed record ActiveAlert(AlertStatus Source, string Title, string Description, string? ServerId, string? ServerCode,
    string SinceChip, string Rule, bool IsCritical)
{
    public bool HasServer => ServerCode is not null;
    public bool IsWarning => !IsCritical;
}

/* Строка ленты истории алертов; Count > 1 — несколько одинаковых срабатываний за день, сложенных в одну */
public sealed record HistoryRow(string Title, string Subtitle, string Duration, string Time, bool IsCritical, int Count)
{
    public string CountText => $"×{Count}";
    public bool IsGrouped => Count > 1;
}

public sealed record HistoryDay(string Label, int Count, IReadOnlyList<HistoryRow> Rows)
{
    public string Header => Label.ToUpperInvariant();
}

public sealed record RuleRow(string Name, bool IsCritical, string Description, string Condition, int Hits)
{
    public string Level => IsCritical ? Tr("критичное") : Tr("предупреждение");
    public bool IsQuiet => Hits == 0;
}

public sealed record SilenceRow(Guid Id, string Title, string Subtitle);

/* Форма «Новая заглушка»: на сервер или на правило, на сколько, зачем */
public sealed partial class SilenceForm(IReadOnlyList<Choice> servers, IReadOnlyList<Choice> rules, Func<Task> create, Action cancel)
    : ObservableObject
{
    [RelayCommand]
    Task Create() => create();

    [RelayCommand]
    void Cancel() => cancel();

    public IReadOnlyList<Choice> Servers { get; } = servers;
    public IReadOnlyList<Choice> Rules { get; } = rules;
    public IReadOnlyList<Choice> Durations { get; } = AlertsViewModel.DurationChoices;

    [ObservableProperty]
    public partial int ServerIndex { get; set; }

    [ObservableProperty]
    public partial int RuleIndex { get; set; }

    [ObservableProperty]
    public partial int DurationIndex { get; set; }

    [ObservableProperty]
    public partial string Reason { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; set; }

    public bool HasError => Error is not null;
}

/* Раздел «Алерты»: четыре вкладки — что горит сейчас, история, правила, заглушки */
public sealed partial class AlertsViewModel : ScreenViewModel
{
    public static IReadOnlyList<Choice> DurationChoices =>
        [new("1", Tr("1 час")), new("4", Tr("4 часа")), new("morning", Tr("до утра")), new("24", Tr("сутки"))];

    const int FirstRules = 12;
    const int PageRows = 30;

    IReadOnlyList<AlertHistoryEvent> events = [];
    IReadOnlyList<AlertRuleStatus> allRules = [];
    IReadOnlyDictionary<string, string> servers = new Dictionary<string, string>();
    IReadOnlyDictionary<string, string> ruleText = new Dictionary<string, string>();
    DateTimeOffset now = DateTimeOffset.UtcNow;       // «сейчас» для истории — время её ответа
    int historyLimit = PageRows;

    readonly IServiceProvider? services;

    public AlertsViewModel(AppSession session, IRyndaData data, IServiceProvider? services = null) : base(session, data)
    {
        this.services = services;
        Tabs = [new(Tr("Сейчас")), new(Tr("История")), new(Tr("Правила")), new(Tr("Заглушки"))];
        Ranges = [new(Tr("1 д"), 1), new(Tr("7 д"), 7), new(Tr("30 д"), 30)];
        HistoryRange = 1;
    }

    public override string Title => Tr("Алерты");

    public IReadOnlyList<SegItem> Tabs { get; }
    public IReadOnlyList<SegItem> Ranges { get; }

    /* Вкладка: 0 Сейчас, 1 История, 2 Правила, 3 Заглушки */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNowTab), nameof(IsHistoryTab), nameof(IsRulesTab), nameof(IsSilencesTab))]
    public partial int TabIndex { get; set; }

    public bool IsNowTab => TabIndex == 0;
    public bool IsHistoryTab => TabIndex == 1;
    public bool IsRulesTab => TabIndex == 2;
    public bool IsSilencesTab => TabIndex == 3;

    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    // ----- Сейчас -----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCalm))]
    public partial IReadOnlyList<ActiveAlert> Active { get; private set; } = [];

    public bool IsCalm => Active.Count == 0;

    [ObservableProperty]
    public partial string CalmText { get; private set; } = "";

    [ObservableProperty]
    public partial string CalmRules { get; private set; } = "0";

    [ObservableProperty]
    public partial string CalmTargets { get; private set; } = "0";

    [ObservableProperty]
    public partial string? LastEnded { get; private set; }

    [ObservableProperty]
    public partial string? LastEndedRule { get; private set; }

    // ----- История -----

    /* Срок ленты: индекс в Ranges (1 д, 7 д, 30 д) */
    [ObservableProperty]
    public partial int HistoryRange { get; set; }

    [ObservableProperty]
    public partial bool OnlyCritical { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HistoryIsEmpty))]
    public partial IReadOnlyList<HistoryDay> HistoryDays { get; private set; } = [];

    [ObservableProperty]
    public partial bool HistoryHasMore { get; private set; }

    public bool HistoryIsEmpty => HistoryDays.Count == 0;

    partial void OnHistoryRangeChanged(int value) { historyLimit = PageRows; BuildHistory(); }
    partial void OnOnlyCriticalChanged(bool value) { historyLimit = PageRows; BuildHistory(); }

    [RelayCommand]
    void MoreHistory()
    {
        historyLimit += PageRows;
        BuildHistory();
    }

    // ----- Правила -----

    [ObservableProperty]
    public partial string RuleQuery { get; set; } = "";

    [ObservableProperty]
    public partial bool ShowAllRules { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RulesIsEmpty))]
    public partial IReadOnlyList<RuleRow> Rules { get; private set; } = [];

    [ObservableProperty]
    public partial bool RulesHasMore { get; private set; }

    [ObservableProperty]
    public partial string RulesMoreText { get; private set; } = "";

    public bool RulesIsEmpty => Rules.Count == 0;

    partial void OnRuleQueryChanged(string value) => BuildRules();

    [RelayCommand]
    void AllRules()
    {
        ShowAllRules = true;
        BuildRules();
    }

    // ----- Заглушки -----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoSilences))]
    public partial IReadOnlyList<SilenceRow> Silences { get; private set; } = [];

    public bool NoSilences => Silences.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFormOpen))]
    public partial SilenceForm? Form { get; private set; }

    public bool IsFormOpen => Form is not null;

    /* Короткое сообщение о результате действия (заглушка создана, не вышло) */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string? Notice { get; private set; }

    public bool HasNotice => Notice is not null;

    // ---------- чтение ----------

    protected override async Task LoadAsync(CancellationToken ct)
    {
        var serversTask = Data.ServersAsync(ct);
        var alertsTask = Data.AlertsAsync(ct);
        var historyTask = Data.AlertHistoryAsync(30, ct);
        var rulesTask = Data.AlertRulesAsync(ct);
        var silencesTask = Data.SilencesAsync(ct);
        await Task.WhenAll(serversTask, alertsTask, historyTask, rulesTask, silencesTask);

        servers = serversTask.Result.Value.Servers.ToDictionary(s => s.Id, s => s.Title);
        allRules = rulesTask.Result.Value.Rules;
        ruleText = allRules.ToDictionary(r => r.Name, r => Labels.RuleText(r.Description));
        events = historyTask.Result.Value.Events;
        var overview = alertsTask.Result.Value;
        now = historyTask.Result.At;

        Active = overview.Firing.OrderBy(a => a.Severity == "critical" ? 0 : 1).ThenBy(a => a.Since)
            .Select(a => Card(a, overview.At)).ToList();
        Tabs[0].Label = Active.Count > 0 ? Tr($"Сейчас · {Active.Count}") : Tr("Сейчас");
        Summary = $"{allRules.Count} {Labels.Plural(allRules.Count, "правило", "правила", "правил")} · {Session.UpdatedText}";
        CalmText = Tr($"Активных алертов нет. Сейчас следят {allRules.Count} {Labels.Plural(allRules.Count, "правило", "правила", "правил")}, все в порядке.");
        CalmRules = allRules.Count.ToString();
        CalmTargets = overview.TargetsTotal.ToString();
        var last = events.Where(e => !e.Open).OrderByDescending(e => e.End).FirstOrDefault();
        LastEnded = last is null ? null : Tr($"Последний алерт закончился {Labels.ShortDate(last.End)}, {Labels.Time(last.End)}");
        LastEndedRule = last is null ? null : RuleName(last.Rule);

        BuildHistory();
        BuildRules();
        Silences = silencesTask.Result.Value.Select(s => SilenceLine(s, overview.At)).ToList();
    }

    string RuleName(string rule) => ruleText.TryGetValue(rule, out var text) && text.Length > 0 ? text : rule;

    /* Код сервера, к которому относится цель: его назвал API, иначе - из метки server или адреса «web:9100» */
    string? ServerOf(string target, IReadOnlyDictionary<string, string>? labels = null, string? known = null)
    {
        if (known is not null && servers.ContainsKey(known)) return known;
        if (labels is not null && labels.TryGetValue("server", out var s) && servers.ContainsKey(s)) return s;
        var host = target.Split(':', 2)[0];
        return servers.ContainsKey(host) ? host : ServerCodes.From(target) is { } code && servers.ContainsKey(code) ? code : null;
    }

    ActiveAlert Card(AlertStatus a, DateTimeOffset at)
    {
        var server = ServerOf(a.Target, a.Labels, a.Server);
        var since = Tr($"с {Labels.SinceText(a.Since, at)} · {Labels.Duration(at - a.Since)}");
        return new(a, a.Summary, RuleName(a.Rule), server, server is null ? null : Labels.Code(server), since, a.Rule,
            a.Severity == "critical");
    }

    void BuildHistory()
    {
        var days = Ranges[Math.Clamp(HistoryRange, 0, Ranges.Count - 1)].Value;
        var from = now.AddDays(-days);
        var selected = events.Where(e => (e.End >= from || e.Open) && (!OnlyCritical || e.Severity == "critical"))
            .OrderByDescending(e => e.Start).ToList();
        var result = new List<HistoryDay>();
        var rows = 0;
        var more = false;
        foreach (var day in selected.GroupBy(e => Labels.Day(e.Start)))
        {
            var groups = day.GroupBy(e => (e.Rule, e.Target)).ToList();
            var built = new List<HistoryRow>();
            foreach (var group in groups)
            {
                if (rows >= historyLimit) { more = true; break; }
                rows++;
                built.Add(Line(group.ToList()));
            }
            if (built.Count > 0) result.Add(new(Labels.DayLabel(day.Key, now), groups.Count, built));
            if (more) break;
        }
        HistoryDays = result;
        HistoryHasMore = more;
    }

    HistoryRow Line(List<AlertHistoryEvent> list)
    {
        var e = list[0];
        var minutes = list.Sum(x => ((x.Open ? now : x.End) - x.Start).TotalMinutes);
        var server = ServerOf(e.Target);
        var name = server is null ? e.Target : $"{servers[server]} · {Labels.Code(server)}";
        var many = list.Count > 1;
        var duration = many ? Tr($"в сумме {Labels.Duration(minutes)}") : e.Open ? Tr("идёт") : Labels.Duration(minutes);
        var time = many ? Tr($"последний в {Labels.Time(e.Start)}")
            : $"{Labels.Time(e.Start)} — {(e.Open ? Tr("сейчас") : Labels.Time(e.End))}";
        return new(RuleName(e.Rule), $"{name} · {e.Rule}", duration, time, e.Severity == "critical", list.Count);
    }

    void BuildRules()
    {
        var sorted = allRules.OrderByDescending(r => r.Hits30Days).ThenBy(r => r.Name, StringComparer.CurrentCulture).ToList();
        var query = RuleQuery.Trim();
        var found = query.Length == 0 ? sorted
            : sorted.Where(r => $"{r.Name} {RuleName(r.Name)}".Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
        var shown = query.Length > 0 || ShowAllRules ? found : found.Take(FirstRules).ToList();
        Rules = shown.Select(r => new RuleRow(r.Name, r.Severity == "critical", RuleName(r.Name), Condition(r), r.Hits30Days)).ToList();
        RulesHasMore = shown.Count < found.Count;
        RulesMoreText = Tr($"Показать все {found.Count}");
    }

    static string Condition(AlertRuleStatus r) =>
        $"{r.Threshold} · {(r.ForSeconds > 0 ? Tr("держится ") + Labels.Duration(r.ForSeconds / 60) : Tr("сразу"))}";

    SilenceRow SilenceLine(AlertSilence s, DateTimeOffset at)
    {
        string? Value(params string[] names) => s.Matchers.FirstOrDefault(m => names.Contains(m.Name) && m.Value.Length > 0)?.Value;
        var rule = Value("alertname");
        /* Метка сервера у каждого своя: не server и не instance - первая, что не о правиле */
        var target = Value("server", "instance") ?? s.Matchers.FirstOrDefault(m => m.Value.Length > 0 && m.Name is not ("alertname" or "job" or "severity"))?.Value;
        var code = target is null ? null : ServerOf(target);
        var where = code is not null ? Labels.Code(code) : target ?? Tr("все серверы");
        var left = s.EndsAt - at;
        var until = Tr($"до {Labels.Time(s.EndsAt)} · ещё {Labels.Duration(left)}");
        var comment = string.IsNullOrWhiteSpace(s.Comment) ? "" : " · " + s.Comment.Trim();
        return new(Guid.TryParse(s.Id, out var id) ? id : Guid.Empty, $"{rule ?? Tr("Любое правило")} · {where}", until + comment);
    }

    // ---------- действия ----------

    /* Заглушить конкретный алерт на срок: «1», «4», «morning» или «24» (то же, что DurationChoices) */
    public async Task MuteAsync(ActiveAlert alert, string duration)
    {
        var labels = new Dictionary<string, string>(alert.Source.Labels);
        labels.TryAdd("alertname", alert.Rule);
        if (!labels.ContainsKey("instance") && !labels.ContainsKey("server") && !labels.ContainsKey("name"))
            labels["instance"] = alert.Source.Target;
        await Act(() => Data.CreateSilenceAsync(new("alert", HoursFor(duration), Tr("Заглушено из приложения"), labels)), Tr("Заглушка создана"));
    }

    [RelayCommand]
    void NewSilence(ActiveAlert? alert)
    {
        var servs = new List<Choice> { new("all", Tr("Все")) };
        servs.AddRange(servers.Keys.Select(k => new Choice(k, Labels.Code(k))));
        var rules = new List<Choice> { new("any", Tr("Любое правило")) };
        rules.AddRange(allRules.OrderByDescending(r => r.Hits30Days).ThenBy(r => r.Name, StringComparer.CurrentCulture)
            .Select(r => new Choice(r.Name, r.Name)));
        var form = new SilenceForm(servs, rules, CreateSilenceAsync, () => Form = null);
        if (alert?.ServerId is { } id) form.ServerIndex = servs.FindIndex(c => c.Key == id);
        Form = form;
    }

    [RelayCommand]
    void CloseForm() => Form = null;

    public override bool CloseSheet()
    {
        if (Form is null) return false;
        Form = null;
        return true;
    }

    public async Task CreateSilenceAsync()
    {
        if (Form is not { } form) return;
        var server = form.Servers[form.ServerIndex].Key;
        var rule = form.Rules[form.RuleIndex].Key;
        if (server == "all" && rule == "any") { form.Error = Tr("Выберите сервер или правило."); return; }
        if (server != "all" && rule != "any") { form.Error = Tr("Заглушка действует на сервер или на правило — выберите что-то одно."); return; }
        if (string.IsNullOrWhiteSpace(form.Reason)) { form.Error = Tr("Напишите причину, например «обновление сервера»."); return; }
        form.Error = null;
        var target = server != "all" ? "node:" + server : "rule:" + rule;
        var hours = HoursFor(form.Durations[form.DurationIndex].Key);
        if (await Act(() => Data.CreateSilenceAsync(new(target, hours, form.Reason.Trim()), CancellationToken.None), Tr("Заглушка создана")))
            Form = null;
        else form.Error = Notice;
    }

    public Task ExtendAsync(SilenceRow row, double hours) =>
        Act(() => Data.ExtendSilenceAsync(row.Id, hours, Tr("Продлено из приложения")), Tr("Заглушка продлена"));

    public Task RemoveAsync(SilenceRow row) => Act(() => Data.RemoveSilenceAsync(row.Id), Tr("Заглушка снята"));

    async Task<bool> Act(Func<Task> action, string done)
    {
        try
        {
            await action();
            Notice = done;
        }
        catch (Exception e) when (e is ApiException or ApiUnavailableException or TokenStoreException)
        {
            Notice = e.Message;
            return false;
        }
        await ReloadAsync();
        return true;
    }

    /* «до утра» — до 07:00 по местному времени, но не меньше часа; остальное — число часов */
    static double HoursFor(string key)
    {
        if (key != "morning") return double.Parse(key, System.Globalization.CultureInfo.InvariantCulture);
        var now = DateTime.Now;
        var morning = now.Date.AddHours(7);
        if (morning <= now.AddHours(1)) morning = morning.AddDays(1);
        return Math.Round((morning - now).TotalHours, 1);
    }

    /* «Открыть сервер»: раздел «Серверы» и сразу экран этого сервера */
    [RelayCommand]
    void OpenServer(ActiveAlert alert)
    {
        Session.Navigator.Select(Section.Servers);
        if (alert.ServerId is { Length: > 0 } id && services?.GetService<ServersViewModel>() is { } servers) servers.OpenServer(id);
    }

    [RelayCommand]
    void DismissNotice() => Notice = null;
}
