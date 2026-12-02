using System.CommandLine;
using System.Globalization;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Cli;

public static partial class CliApp
{
    static void AddAlertCommands(RootCommand root, Option<bool> json, TextWriter o, TextWriter e,
        CliEnvironment env, Func<ParseResult, Session> open)
    {
        var alerts = new Command("alerts", "Алерты, история и правила мониторинга");
        var overview = new Command("overview", "Текущее состояние алертов и мониторинга");
        var days = new Option<int>("--days") { Description = "Период истории: 1, 7, 30 или 60 дней", DefaultValueFactory = _ => 30 };
        days.Validators.Add(r =>
        {
            if (r.GetValue(days) is not (1 or 7 or 30 or 60)) r.AddError("Период истории — 1, 7, 30 или 60 дней.");
        });
        var history = new Command("history", "История срабатываний за выбранный период") { days };
        var rules = new Command("rules", "Правила мониторинга и число срабатываний за 30 дней");
        alerts.Subcommands.Add(overview);
        alerts.Subcommands.Add(history);
        alerts.Subcommands.Add(rules);
        root.Subcommands.Add(alerts);

        var silence = new Command("silence", "Заглушки Alertmanager");
        var list = new Command("list", "Действующие и запланированные заглушки");
        var target = new Argument<string>("цель") { Description = "node:<узел>, rule:<правило>, instance:<цель мониторинга> или alert" };
        var labels = new Option<string[]>("--label")
        {
            Description = "Метка отдельного алерта в виде имя=значение. Укажите ключ --label для каждой метки",
            Arity = ArgumentArity.OneOrMore,
        };
        var hours = new Option<double>("--hours") { Description = "Длительность в часах (от 1 до 2160, дробь через точку)", Required = true };
        hours.CustomParser = r =>
        {
            if (double.TryParse(r.Tokens[0].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value is >= 1 and <= 2160)
                return value;
            r.AddError("Длительность — от 1 до 2160 часов.");
            return 0;
        };
        var reason = new Option<string>("--reason") { Description = "Причина заглушки (до 500 знаков)", Required = true };
        reason.Validators.Add(r =>
        {
            if (r.GetValue(reason)?.Trim().Length is not (>= 1 and <= 500)) r.AddError("Укажите причину заглушки длиной от 1 до 500 знаков.");
        });
        var id = new Argument<Guid>("id") { Description = "Полный идентификатор из rynda silence list" };
        var create = new Command("create", "Создать заглушку на указанный срок") { target, hours, reason, labels };
        var extend = new Command("extend", "Добавить указанное число часов к сроку заглушки") { id, hours, reason };
        var remove = new Command("remove", "Снять заглушку") { id };
        foreach (var command in new[] { list, create, extend, remove }) silence.Subcommands.Add(command);
        root.Subcommands.Add(silence);

        AlertsSource Source(Session s) => new(s.Api, s.Cache, env.Time);

        Func<ParseResult, CancellationToken, Task<int>> Read<T>(
            Func<AlertsSource, ParseResult, CancellationToken, Task<(Fetched<T>, string?)>> load,
            Action<TextWriter, Fetched<T>, string?, CliEnvironment> show) =>
            (p, ct) => Guard(e, changes: false, async () =>
            {
                using var s = open(p);
                var (data, offlineReason) = await load(Source(s), p, ct);
                if (p.GetValue(json)) Json(o, data, offlineReason);
                else show(o, data, offlineReason, env);
                Warn(e, s);
                return data.Origin == DataOrigin.Live ? Ok : Stale;
            });

        var readOverview = Read((s, _, ct) => s.OverviewAsync(ct), Format.Alerts);
        alerts.SetAction(readOverview);
        overview.SetAction(readOverview);
        history.SetAction(Read((s, p, ct) => s.HistoryAsync(p.GetValue(days), ct), Format.AlertHistory));
        rules.SetAction(Read((s, _, ct) => s.RulesAsync(ct), Format.AlertRules));
        var readSilences = Read((s, _, ct) => s.SilencesAsync(ct), Format.Silences);
        silence.SetAction(readSilences);
        list.SetAction(readSilences);

        Task<int> Mutate<T>(ParseResult p, Func<ApiClient, Task<T>> change, Func<T, string> describe) =>
            Guard(e, changes: true, cached: false, async () =>
            {
                using var s = open(p);
                T result;
                try { result = await change(s.Api); }
                catch (PartialSilenceCreationException)
                {
                    Source(s).InvalidateSilences();
                    Warn(e, s);
                    throw;
                }
                Source(s).InvalidateSilences();
                if (p.GetValue(json)) Json(o, new Fetched<T>(result, env.Time.GetUtcNow(), DataOrigin.Live), null);
                else o.WriteLine(describe(result));
                Warn(e, s);
                return Ok;
            }, verifyAfter: "rynda silence list");

        create.SetAction((p, ct) =>
        {
            var scope = p.GetValue(target)!.Trim();
            var parts = scope.Split(':', 2);
            if (scope != "alert" && (parts.Length != 2 || parts[0] is not ("node" or "rule" or "instance") || string.IsNullOrWhiteSpace(parts[1])))
            {
                e.WriteLine("Укажите цель node:<узел>, rule:<правило>, instance:<цель мониторинга> или alert.");
                return Task.FromResult(Failed);
            }
            var exact = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var label in p.GetValue(labels) ?? [])
            {
                var separator = label.IndexOf('=');
                if (separator <= 0 || !exact.TryAdd(label[..separator], label[(separator + 1)..]))
                {
                    e.WriteLine("Укажите каждую метку один раз в виде --label имя=значение.");
                    return Task.FromResult(Failed);
                }
            }
            if ((scope == "alert" && (!exact.ContainsKey("alertname") || exact.Count < 2)) || (scope != "alert" && exact.Count > 0))
            {
                e.WriteLine("Для цели alert укажите метку alertname и ещё хотя бы одну метку. Для остальных целей --label не используется.");
                return Task.FromResult(Failed);
            }

            var request = new CreateSilenceRequest(scope, p.GetValue(hours), p.GetValue(reason)!.Trim(), exact.Count == 0 ? null : exact);
            return Mutate(p, api => api.CreateSilenceAsync(request, ct), r => $"Созданы заглушки {string.Join(", ", r.Ids)}.");
        });

        extend.SetAction((p, ct) => Mutate(p,
            api => api.ExtendSilenceAsync(p.GetValue(id), new(p.GetValue(hours), p.GetValue(reason)!.Trim()), ct),
            r => $"Заглушка {r.Id} продлена."));

        remove.SetAction((p, ct) => Mutate(p, async api =>
        {
            var silenceId = p.GetValue(id);
            await api.RemoveSilenceAsync(silenceId, ct);
            return new { Id = silenceId };
        }, r => $"Заглушка {r.Id} снята."));
    }
}
