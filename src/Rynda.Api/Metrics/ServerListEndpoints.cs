using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Rynda.Api.Data;
using Rynda.Core;

namespace Rynda.Api.Metrics;

/* Список серверов — одно место для правки (docs/api-design.md §3): названия, порядок, скрытые. Новый сервер из
   мониторинга добавляется сам (MetricsService), здесь ему дают название и место. Нужен вход и постоянный пароль
   (политика по умолчанию) */
public static class ServerListEndpoints
{
    public const int MaxTitle = 60;

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/settings/servers", async (RyndaDb db, MetricsService m, CancellationToken ct) =>
            Results.Ok(new ServerListResponse(await ListAsync(db, m, ct))));

        api.MapMethods("/settings/servers/{name}", ["PATCH"], Edit);
        api.MapDelete("/settings/servers/{name}", Remove);
    }

    /* Сначала — опрос мониторинга (он же добавит новые серверы), потом — таблица: только что появившийся сервер уже
       в списке. Prometheus не ответил — список всё равно есть, «в мониторинге» — неизвестно */
    static async Task<IReadOnlyList<ServerEntry>> ListAsync(RyndaDb db, MetricsService m, CancellationToken ct)
    {
        var monitored = await MonitoredOrNull(m);
        return Entries(await db.Servers.AsNoTracking().ToListAsync(ct), monitored);
    }

    /* Порядок — один и тот же везде: по месту, при равных — по коду (порядковое сравнение, не по языку) */
    static IReadOnlyList<ServerEntry> Entries(IEnumerable<Server> rows, IReadOnlySet<string>? monitored) =>
        rows.OrderBy(s => s.Sort).ThenBy(s => s.Name, StringComparer.Ordinal)
            .Select((s, i) => new ServerEntry(s.Name, s.Title, i + 1, s.Hidden, s.NeedsTitle, monitored?.Contains(s.Name))).ToList();

    /* Для «убрать»: видел ли мониторинг сервера за последний час; пусто, история неполна (Prometheus работает меньше
       часа) или не ответил — «неизвестно» */
    static async Task<IReadOnlySet<string>?> SeenRecentlyOrNull(MetricsService m)
    {
        try { return await m.SeenRecentlyAsync() is { Count: > 0 } seen ? seen : null; }
        catch (PrometheusUnavailableException) { return null; }
    }

    static async Task<IReadOnlySet<string>?> MonitoredOrNull(MetricsService m)
    {
        /* Пустой ответ — тоже «неизвестно»: у живого парка серверы в мониторинге есть всегда, пусто — это Prometheus только
           перезапустился или потерял задания, а не «все серверы выведены». Иначе remove удалил бы запись живого сервера
           с его названием и местом. Не ответила база (после уже сохранённой правки) — «неизвестно», а не ошибка */
        try { return await m.MonitoredAsync() is { Count: > 0 } seen ? seen : null; }
        catch (Exception e) when (e is PrometheusUnavailableException or System.Data.Common.DbException) { return null; }
    }

    /* Убрать сервер: мониторинг не видел его весь последний час (выведенный сервер, временная метка) — удалить запись
       совсем; видел, или история неполна (Prometheus работает меньше часа), или не ответил — только скрыть: иначе живой
       сервер потерял бы название и место. Что сделано — видно по ответу: записи нет — удалена, есть со «скрыт» — скрыта */
    static async Task<IResult> Remove(string name, RyndaDb db, MetricsService m, CancellationToken ct)
    {
        if (!ServerCodes.IsValid(name)) return NotFound(name);
        /* Удалить — только если мониторинг не видел сервер весь последний час: после перезапуска Prometheus мгновенный
           ответ неполон, и живой сервер с названием и местом пропал бы */
        var seen = await SeenRecentlyOrNull(m);
        m.Invalidate();
        var monitored = await MonitoredOrNull(m);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        /* Порядок блокировок - как в WatchService: сначала записи Rynda, потом серверы. Наоборот две правки ждали бы друг друга */
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE watches IN SHARE ROW EXCLUSIVE MODE", ct);
        var rows = await db.Servers.FromSql($"SELECT * FROM servers FOR UPDATE").ToListAsync(ct);
        if (rows.FirstOrDefault(r => r.Name == name) is not { } row) return NotFound(name);
        if (await db.Watches.AnyAsync(w => w.Server == name, ct))
            return Problems.Of(409, "server_is_watched", Tr("Сервер добавлен в Rynda"), Tr($"Уберите его там, где добавляли: в приложении, командой rynda remove или в rynda.yml."));
        if (seen is { } recent && !recent.Contains(name))
        {
            db.Servers.Remove(row);
            rows.Remove(row);
        }
        else row.Hidden = true;
        return await SaveAsync(db, m, tx, rows, monitored, ct);
    }

    /* Сохранить, перенумеровать 1…N и ответить новым списком — из того, что уже в памяти: если база отвалится сразу
       после фиксации, правка не должна выглядеть как ошибка */
    static async Task<IResult> SaveAsync(RyndaDb db, MetricsService m, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx,
        List<Server> rows, IReadOnlySet<string>? monitored, CancellationToken ct)
    {
        var ordered = rows.OrderBy(r => r.Sort).ThenBy(r => r.Name, StringComparer.Ordinal).ToList();
        for (var i = 0; i < ordered.Count; i++) ordered[i].Sort = i + 1;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        m.Invalidate();
        return Results.Ok(new ServerListResponse(Entries(ordered, monitored ?? await MonitoredOrNull(m))));
    }

    static async Task<IResult> Edit(string name, ServerEditRequest? body, RyndaDb db, MetricsService m, CancellationToken ct)
    {
        if (body is null || (body.Title, body.Position, body.Hidden) is (null, null, null))
            return Problems.BadRequest(Tr("Укажите, что поменять: title (название), position (место с 1) или hidden."));
        string? title = null;
        if (body.Title is { } raw)
        {
            title = raw.Trim();
            if (title.Length is 0 or > MaxTitle || title.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is
                    UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
                return Problems.BadRequest(Tr($"Название — от 1 до {MaxTitle} знаков, без управляющих и невидимых символов."));
        }
        if (body.Position is < 1) return Problems.BadRequest(Tr("Место в списке — с 1."));
        if (!ServerCodes.IsValid(name)) return NotFound(name);

        /* Строки списка — под блокировкой: два одновременных перемещения не перепутают порядок */
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        /* Порядок блокировок - как в WatchService: сначала записи Rynda, потом серверы. Наоборот две правки ждали бы друг друга */
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE watches IN SHARE ROW EXCLUSIVE MODE", ct);
        var rows = await db.Servers.FromSql($"SELECT * FROM servers FOR UPDATE").ToListAsync(ct);
        if (rows.FirstOrDefault(r => r.Name == name) is not { } row) return NotFound(name);
        /* Сервер, добавленный через Rynda: у записи из файла название и видимость меняются в файле, у остальных название одно на двоих */
        if ((title is not null || body.Hidden is not null) && await db.Watches.SingleOrDefaultAsync(w => w.Server == name, ct) is { } watch)
        {
            if (watch.Managed) return Watches.WatchException.Managed().Result;
            if (title is not null && title != watch.Title) (watch.Title, watch.Version) = (title, watch.Version + 1);
        }

        if (title is not null) (row.Title, row.NeedsTitle) = (title, false);
        if (body.Hidden is { } hidden) row.Hidden = hidden;
        /* Место — среди всех, включая скрытые; больше длины списка — в конец. Порядок перенумеровывается 1…N */
        if (body.Position is { } pos)
        {
            var ordered = rows.OrderBy(r => r.Sort).ThenBy(r => r.Name, StringComparer.Ordinal).ToList();
            ordered.Remove(row);
            ordered.Insert(Math.Min(pos, ordered.Count + 1) - 1, row);
            for (var i = 0; i < ordered.Count; i++) ordered[i].Sort = i + 1;
        }
        return await SaveAsync(db, m, tx, rows, null, ct);
    }

    static IResult NotFound(string name) =>
        Problems.Of(404, "server_not_found", Tr("Сервер не найден"), Tr($"Сервера «{(name.Length > 40 ? name[..40] : name)}» нет в списке."));
}
