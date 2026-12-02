using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Rynda.Api;
using Rynda.Api.Alerts;
using Rynda.Api.Auth;
using Rynda.Api.Catalog;
using Rynda.Api.Data;
using Rynda.Api.Incidents;
using Rynda.Api.Metrics;
using Rynda.Api.Notifications;

/* Служебная команда на dorm: rynda-api-admin set-temporary-password — задать (или сбросить, если забыт) временный пароль
   (AdminCommands). Обёртка rynda-api-admin запускает её от пользователя rynda с настройками службы.
   Первое слово без «-» и «=» — команда; неизвестная команда (опечатка) — ошибка, а не запуск второго веб-сервера */
var command = args.FirstOrDefault() is { } first && !first.StartsWith('-') && !first.Contains('=') ? first : null;
if (command is not null and not "set-temporary-password")
{
    Console.Error.WriteLine($"Неизвестная команда «{command}». Есть: set-temporary-password — задать временный пароль.");
    return 2;
}
var builder = WebApplication.CreateBuilder(command is null ? args : args[1..]);

/* База rynda на dorm (#9): строка подключения — ConnectionStrings:Rynda (на dorm — из /etc/rynda/api.env). Читается
   при создании контекста, а не здесь: тестовая фабрика подставляет свою базу позже, чем выполняется эта строка */
builder.Services.AddDbContext<RyndaDb>((sp, o) =>
    o.UseNpgsql(sp.GetRequiredService<IConfiguration>().GetConnectionString("Rynda")).UseSnakeCaseNamingConvention());

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.Configure<Argon2Options>(builder.Configuration.GetSection("Auth:Argon2"));
builder.Services.Configure<LoginThrottleOptions>(builder.Configuration.GetSection("Auth:Throttle"));
builder.Services.Configure<PasswordOptions>(builder.Configuration.GetSection("Auth:Password"));
/* Запросы к API маленькие (JSON входа, правки каталога): большое тело — ошибка или попытка забить память dorm */
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 64 * 1024);
builder.Services.AddSingleton<PasswordHasher>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddScoped<PasswordStore>();

/* Схема входа не «по умолчанию»: токен проверяется только там, где его требует политика, — открытые адреса базу не трогают */
builder.Services.AddAuthentication()
    .AddScheme<AuthenticationSchemeOptions, DeviceTokenAuthentication>(DeviceTokenAuthentication.SchemeName, null);
/* Закрыто всё, кроме явно открытого (AllowAnonymous): новый метод, добавленный «по образцу» и без отметки о входе,
   не окажется открытым всему интернету через panel.deev.su. По умолчанию нужен ещё и постоянный пароль */
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(Policies.Full)
    .AddPolicy(Policies.Device, Policies.AnyDevice);

/* Prometheus на SPB — шлюз к метрикам (#11) */
builder.Services.Configure<PrometheusOptions>(builder.Configuration.GetSection("Prometheus"));
builder.Services.AddHttpClient(MetricsService.HttpClientName, (sp, c) =>
{
    var o = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PrometheusOptions>>().Value;
    c.BaseAddress = new Uri(o.Url.EndsWith('/') ? o.Url : o.Url + "/");
    c.Timeout = o.Timeout;
});
builder.Services.AddMemoryCache();
builder.Services.AddCatalogStatus();
builder.Services.AddSingleton<MetricsService>();
builder.Services.Configure<AlertmanagerOptions>(builder.Configuration.GetSection("Alertmanager"));
builder.Services.AddHttpClient<Alertmanager>()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .RemoveAllLoggers();
builder.Services.AddScoped<AlertReadService>();
builder.Services.AddScoped<SilenceService>();
builder.Services.AddScoped<IncidentReadService>();
builder.Services.AddNotifications(builder.Configuration);

builder.Services.AddProblemDetails(o => o.CustomizeProblemDetails = Problems.Customize);
builder.Services.AddExceptionHandler<ErrorHandler>();

var app = builder.Build();

/* Без строки подключения API в разработке стартует (адреса без базы — /health — работают), а в рабочем режиме — нет:
   служба без базы бесполезна, и лучше упасть при старте, чем отвечать 503 на всё */
var connection = app.Configuration.GetConnectionString("Rynda");
if (string.IsNullOrWhiteSpace(connection) && !app.Environment.IsDevelopment())
    throw new InvalidOperationException("Не задана строка подключения ConnectionStrings:Rynda (на dorm — /etc/rynda/api.env)");
try
{
    if (!string.IsNullOrWhiteSpace(connection))
    {
        /* Миграции — при старте: служба одна, база своя; не применилась — служба не стартует, и это видно в журнале */
        using var scope = app.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<RyndaDb>().Database.Migrate();
    }
    if (command is not null)
        return await AdminCommands.SetTemporaryPasswordAsync(app.Services,
            Console.IsInputRedirected ? Console.In.ReadLine() : null, Console.Out, Console.Error);
}
catch (Exception e) when (command is not null && ErrorHandler.IsDatabaseDown(e))
{
    /* Команду запускает человек («забыл пароль») — ему нужен ответ словами, а не стек вызовов */
    Console.Error.WriteLine($"База rynda недоступна — пароль НЕ задан. Проверьте PostgreSQL на dorm и повторите. ({e.Message})");
    return 1;
}

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();

/* Все адреса API — под /rynda/api: так Caddy на SPB отдаёт их из panel.deev.su (#14), а у самой панели свои /api/…
   (/api/hub, /api/alerts) — пересечься не на чем. Локально путь тот же, чтобы клиенту не было разницы. */
var api = app.MapGroup("/rynda/api");

/* Проверка «жив ли API» — для Prometheus (blackbox, правило мониторинга) и для клиента: без входа и без базы,
   чтобы «API лежит» не путалось с «база лежит». Версию не отдаём: ответ виден анонимно, а Prometheus она не нужна */
api.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

AuthEndpoints.Map(api);
MetricsEndpoints.Map(api);
ServerListEndpoints.Map(api);
CatalogEndpoints.Map(api);
AlertEndpoints.Map(api);
IncidentEndpoints.Map(api);
NotificationsEndpoints.Map(api);

app.Run();
return 0;

/* Для интеграционных тестов (WebApplicationFactory<Program>) */
public partial class Program;
