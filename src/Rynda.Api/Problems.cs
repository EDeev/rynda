using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Rynda.Api;

/* Единый формат ошибок — RFC 9457 (application/problem+json), текст по-русски: что случилось и что делать.
   Поле code — для приложения: по нему клиент решает, что показать (сменить пароль, войти заново, подождать), не разбирая
   текст (docs/api-design.md §3) */
public static class Problems
{
    public static IResult Of(int status, string code, string title, string detail, Action<HttpContext>? headers = null) =>
        new ProblemResult(status, code, title, detail, headers);

    public static Task WriteAsync(HttpContext http, int status, string code, string title, string detail) =>
        Of(status, code, title, detail).ExecuteAsync(http);

    public static IResult BadRequest(string detail) => Of(400, "invalid_request", Tr("Неверный запрос"), detail);

    internal static IResult AlertmanagerUnavailable(string detail, IReadOnlyList<string>? confirmedIds = null)
    {
        var extensions = new Dictionary<string, object?> { ["code"] = "alertmanager_unavailable" };
        if (confirmedIds is not null)
        {
            extensions["confirmedIds"] = confirmedIds;
            extensions["outcomeUnknown"] = true;
        }
        return Results.Problem(statusCode: 503, title: Tr("Alertmanager недоступен"), detail: detail, extensions: extensions);
    }

    /* Ответы, которые пишет сам ASP.NET (неверное тело, неизвестный адрес, не тот метод), — тоже с кодом и по-русски */
    public static void Customize(ProblemDetailsContext ctx)
    {
        var p = ctx.ProblemDetails;
        if (p.Extensions.ContainsKey("code")) return;
        (p.Extensions["code"], p.Title, p.Detail) = p.Status switch
        {
            400 => ("invalid_request", Tr("Неверный запрос"), Tr("Тело запроса не разобрано: нужен JSON с полями метода.")),
            404 => ("not_found", Tr("Не найдено"), Tr("Такого адреса в API нет.")),
            405 => ("method_not_allowed", Tr("Метод не подходит"), Tr("У этого адреса нет такого метода.")),
            413 => ("too_large", Tr("Слишком большой запрос"), Tr("Запрос больше допустимого.")),
            415 => ("unsupported_media_type", Tr("Неверный формат"), Tr("Тело запроса — JSON (Content-Type: application/json).")),
            _ => ("error", p.Title, p.Detail),
        };
    }

    sealed class ProblemResult(int status, string code, string title, string detail, Action<HttpContext>? headers) : IResult
    {
        public Task ExecuteAsync(HttpContext http)
        {
            headers?.Invoke(http);
            return Results.Problem(statusCode: status, title: title, detail: detail,
                extensions: new Dictionary<string, object?> { ["code"] = code }).ExecuteAsync(http);
        }
    }
}

/* Исключения → ответ:
   - нет связи с базой (сервер перегружен, PostgreSQL перезапускается, база недоступна) — 503 «попробуйте позже», а не
     401: приложение не должно решить, что токен плохой, и выкинуть владельца из входа;
   - конфликт версий (правку сделали на другом устройстве) — 409;
   - неверное тело запроса — 400;
   - клиент сам оборвал запрос — ничего не отвечаем и не шумим в журнале;
   - всё остальное, включая ошибки SQL при живой базе, — 500 без подробностей наружу (подробности — в журнале службы):
     ошибка в запросе — не «база лежит», клиент не должен бесконечно повторять */
public sealed class ErrorHandler(ILogger<ErrorHandler> log) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception ex, CancellationToken ct)
    {
        if (ex is OperationCanceledException && http.RequestAborted.IsCancellationRequested) return true;
        if (ex is BadHttpRequestException { StatusCode: 413 })
        {
            await Problems.WriteAsync(http, 413, "too_large", Tr("Слишком большой запрос"), Tr("Тело запроса больше 64 КБ."));
            return true;
        }
        if (ex is BadHttpRequestException bad)
        {
            await Problems.WriteAsync(http, bad.StatusCode, "invalid_request", Tr("Неверный запрос"),
                Tr("Тело запроса не разобрано: нужен JSON с полями метода."));
            return true;
        }
        if (ex is Alerts.AlertmanagerUnavailableException)
        {
            log.LogWarning("Alertmanager недоступен при обращении к {Path}", http.Request.Path);
            var detail = HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method)
                ? Tr("Alertmanager не ответил корректно. Обновите данные через минуту.")
                : Tr("Результат изменения неизвестен. Проверьте список заглушек перед повторной попыткой.");
            await Problems.AlertmanagerUnavailable(detail).ExecuteAsync(http);
            return true;
        }
        if (ex is Metrics.PrometheusUnavailableException pu)
        {
            log.LogWarning("Prometheus недоступен: {Message}", pu.Message);
            await Problems.WriteAsync(http, 502, "prometheus_unavailable", Tr("Мониторинг недоступен"),
                Tr("Prometheus не ответил — попробуйте через минуту. Приложение показывает последние сохранённые данные."));
            return true;
        }
        if (IsDatabaseDown(ex))
        {
            log.LogWarning(ex, "База недоступна: {Path}", http.Request.Path);
            await Problems.WriteAsync(http, 503, "db_unavailable", Tr("База недоступна"),
                Tr("API не достучался до своей базы — попробуйте через минуту. Приложение показывает последние сохранённые данные."));
            return true;
        }
        if (ex is DbUpdateConcurrencyException)
        {
            await Problems.WriteAsync(http, 409, "conflict", Tr("Изменено на другом устройстве"),
                Tr("Запись успели изменить с другого устройства — обновите данные и повторите."));
            return true;
        }
        log.LogError(ex, "Ошибка API: {Method} {Path}", http.Request.Method, http.Request.Path);
        await Problems.WriteAsync(http, 500, "internal", Tr("Внутренняя ошибка API"),
            Tr("Что-то пошло не так на стороне API — подробности в журнале службы rynda-api на сервере."));
        return true;
    }

    /* Связь, а не данные: ошибка соединения Npgsql (без ответа сервера) или ответ сервера из классов «соединение» (08),
       «нехватка ресурсов» (53), «сервер останавливается» (57P), «базы нет» (3D000); таймаут */
    internal static bool IsDatabaseDown(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is PostgresException pg)
                return pg.SqlState.StartsWith("08", StringComparison.Ordinal) || pg.SqlState.StartsWith("53", StringComparison.Ordinal)
                    || pg.SqlState.StartsWith("57P", StringComparison.Ordinal) || pg.SqlState == "3D000";
            if (e is NpgsqlException or TimeoutException) return true;
        }
        return false;
    }
}
