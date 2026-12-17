using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Rynda.Api;
using Rynda.Api.Alerts;
using Rynda.Api.Auth;
using Rynda.Api.Catalog;
using Rynda.Api.Data;
using Rynda.Api.Incidents;
using Rynda.Api.Metrics;
using Rynda.Api.Watches;
using Rynda.Api.Notifications;
using Rynda.Api.Setup;

/* Мастер установки: rynda-setup (Setup/SetupCommand). Он же запускает служебные команды ниже от имени службы.
   Первое слово без «-» и «=» — команда; неизвестная команда (опечатка) — ошибка, а не запуск второго веб-сервера */
if (args is ["setup", ..]) return await SetupCommand.RunAsync(args[1..]);
var command = args.FirstOrDefault() is { } first && !first.StartsWith('-') && !first.Contains('=') ? first : null;
if (command is not null && !ServiceCommands.Names.Contains(command))
{
    Console.Error.WriteLine(Tr($"Неизвестная команда «{command}». Есть: {string.Join(", ", ServiceCommands.Names)}."));
    return 2;
}
var builder = command is null ? WebApplication.CreateBuilder(args)
    : WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
/* Настройки, записанные мастером: переменные окружения и ключи запуска важнее файла */
if (Environment.GetEnvironmentVariable("RYNDA_CONFIG") is { Length: > 0 } settings)
{
    var sources = builder.Configuration.Sources;
    var json = new Microsoft.Extensions.Configuration.Json.JsonConfigurationSource { Path = settings, Optional = false };
    json.ResolveFileProvider();
    sources.Insert(sources.Select((s, i) => (s, i)).FirstOrDefault(x => x.s is Microsoft.Extensions.Configuration.EnvironmentVariables.EnvironmentVariablesConfigurationSource { Prefix: null or "" }, (null!, sources.Count)).Item2, json);
}
/* Язык службы: его спрашивает мастер. На нём журнал команд и всё, что не относится к запросу приложения */
Use(builder.Configuration["Language"]);
/* Ответ команды читает мастер: журнал - в поток ошибок */
if (command is not null)
{
    builder.Logging.ClearProviders().AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace).SetMinimumLevel(LogLevel.Warning);
}

/* База rynda: строка подключения — ConnectionStrings:Rynda (у службы — из /etc/rynda/server.json). Читается
   при создании контекста, а не здесь: тестовая фабрика подставляет свою базу позже, чем выполняется эта строка */
builder.Services.AddDbContext<RyndaDb>((sp, o) =>
    o.UseNpgsql(sp.GetRequiredService<IConfiguration>().GetConnectionString("Rynda")).UseSnakeCaseNamingConvention());

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.Configure<Argon2Options>(builder.Configuration.GetSection("Auth:Argon2"));
builder.Services.Configure<LoginThrottleOptions>(builder.Configuration.GetSection("Auth:Throttle"));
builder.Services.Configure<PasswordOptions>(builder.Configuration.GetSection("Auth:Password"));
/* Запросы к API маленькие (JSON входа, правки каталога): большое тело — ошибка или попытка забить память сервера */
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 64 * 1024);
builder.Services.AddSingleton<PasswordHasher>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddScoped<PasswordStore>();
builder.Services.AddScoped<PairingCodes>();

/* Схема входа не «по умолчанию»: токен проверяется только там, где его требует политика, — открытые адреса базу не трогают */
builder.Services.AddAuthentication()
    .AddScheme<AuthenticationSchemeOptions, DeviceTokenAuthentication>(DeviceTokenAuthentication.SchemeName, null);
/* Закрыто всё, кроме явно открытого (AllowAnonymous): новый метод, добавленный «по образцу» и без отметки о входе,
   не окажется открытым всему интернету. По умолчанию нужен ещё и постоянный пароль */
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(Policies.Full)
    .AddPolicy(Policies.Device, Policies.AnyDevice);

/* Шлюз к метрикам Prometheus */
builder.Services.Configure<PrometheusOptions>(builder.Configuration.GetSection("Prometheus"));
builder.Services.AddHttpClient(MetricsService.HttpClientName, (sp, c) =>
{
    var o = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PrometheusOptions>>().Value;
    c.BaseAddress = new Uri(o.Url.EndsWith('/') ? o.Url : o.Url + "/");
    c.Timeout = o.Timeout;
});
builder.Services.AddMemoryCache();
builder.Services.AddCatalogStatus();
builder.Services.AddSingleton<PromLayouts>();
builder.Services.Configure<NamesOptions>(builder.Configuration.GetSection("Names"));
builder.Services.AddSingleton<MetricsService>();

/* То, за чем следит сама Rynda: записи, проверки, rynda.yml */
builder.Services.AddSingleton<WatchList>();
builder.Services.AddSingleton<IResolver, SystemResolver>();
builder.Services.AddSingleton<Prober>();
builder.Services.AddSingleton<WatchRunner>();
builder.Services.Configure<SecretsOptions>(builder.Configuration.GetSection("Secrets"));
builder.Services.AddSingleton<SecretBox>();
builder.Services.AddSingleton<PrometheusAccess>();
builder.Services.AddScoped<WatchService>();
builder.Services.Configure<ConfigFileOptions>(builder.Configuration.GetSection("Config"));
if (command is null) builder.Services.AddHostedService<RyndaFileSync>();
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
    throw new InvalidOperationException(Tr("Не задана строка подключения ConnectionStrings:Rynda (у службы — в /etc/rynda/server.json, его пишет мастер rynda-setup)"));
try
{
    if (command is not null) return await ServiceCommands.RunAsync(command, args[1..], app.Services, Console.Out, Console.Error);
    if (!string.IsNullOrWhiteSpace(connection))
    {
        /* Миграции — при старте: служба одна, база своя; не применилась — служба не стартует, и это видно в журнале */
        using var scope = app.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<RyndaDb>().Database.Migrate();
    }
}
catch (Exception e) when (command is not null && ErrorHandler.IsDatabaseDown(e))
{
    /* Команду запускает человек («забыл пароль») — ему нужен ответ словами, а не стек вызовов */
    Console.Error.WriteLine(Tr($"База rynda недоступна, ничего не сделано. Проверьте PostgreSQL и повторите. ({e.Message})"));
    return 1;
}

/* Отвечаем на языке приложения; не назвало - на языке службы */
app.Use((http, next) =>
{
    if (FromHeader(http.Request.Headers.AcceptLanguage) is { } language) UseHere(language);
    return next(http);
});
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();

/* Все адреса API — под /rynda/api: так их можно отдавать с домена, на котором есть и другой сайт. Локально путь тот же,
   чтобы клиенту не было разницы. */
var api = app.MapGroup("/rynda/api");

/* Проверка «жив ли API» — для Prometheus (blackbox, правило мониторинга) и для клиента: без входа и без базы,
   чтобы «API лежит» не путалось с «база лежит». Версию не отдаём: ответ виден анонимно, а Prometheus она не нужна */
api.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

AuthEndpoints.Map(api);
MetricsEndpoints.Map(api);
ServerListEndpoints.Map(api);
CatalogEndpoints.Map(api);
WatchEndpoints.Map(api);
AlertEndpoints.Map(api);
IncidentEndpoints.Map(api);
NotificationsEndpoints.Map(api);

app.Run();
return 0;

/* Для интеграционных тестов (WebApplicationFactory<Program>) */
public partial class Program;
