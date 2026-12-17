using System.Net;
using Microsoft.Extensions.Options;
using Rynda.Push;
using Rynda.Relay;

/* Посредник уведомлений Rynda. Слушает только этот сервер, снаружи стоит Caddy. Не хранит ни текстов, ни адресов серверов, ни
   токенов телефонов: на диске секрет подписи и список отозванных установок */
var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, RelayJson.Default));
builder.WebHost.ConfigureKestrel(k => { k.Limits.MaxRequestBodySize = 8 * 1024; k.AddServerHeader = false; });
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp =>
{
    var c = sp.GetRequiredService<IConfiguration>();
    var l = new RelayLimits();
    int Of(string name, int usual) => int.TryParse(c["Limits:" + name], out var n) && n > 0 ? n : usual;
    return new RelayLimits
    {
        PerInstallationHour = Of(nameof(l.PerInstallationHour), l.PerInstallationHour), PerInstallationDay = Of(nameof(l.PerInstallationDay), l.PerInstallationDay),
        PerPhoneHour = Of(nameof(l.PerPhoneHour), l.PerPhoneHour), NewPerAddressDay = Of(nameof(l.NewPerAddressDay), l.NewPerAddressDay), NewPerDay = Of(nameof(l.NewPerDay), l.NewPerDay),
    };
});
builder.Services.AddSingleton(sp => new Keys(sp.GetRequiredService<IConfiguration>()["Directory"]
    ?? Environment.GetEnvironmentVariable("STATE_DIRECTORY") ?? throw new InvalidOperationException("Не задана папка посредника (Directory)"), sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) }) { BaseAddress = FcmClient.Address, Timeout = TimeSpan.FromSeconds(12) });
builder.Services.AddSingleton<IFirebaseAccessToken>(sp => new ServiceAccount(sp.GetRequiredService<IConfiguration>()["Firebase:ServiceAccountFile"], sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton(sp => new FcmClient(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<IFirebaseAccessToken>(), sp.GetRequiredService<IConfiguration>()["Firebase:ProjectId"], sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<RelayService>();

var app = builder.Build();
_ = app.Services.GetRequiredService<RelayService>();   // секрет создаётся при старте, а не в первом запросе
app.MapGet("/health", () => Results.Text("{\"status\":\"ok\"}", "application/json"));
app.MapPost("/" + RelayApi.Register, (HttpContext http, RelayService relay) => relay.Register(http));
app.MapPost("/" + RelayApi.Push, (HttpContext http, RelayMessage message, RelayService relay) => relay.PushAsync(http, message));
/* Только для Prometheus на этом же сервере: Caddy этот адрес наружу не отдаёт */
app.MapGet("/metrics", (RelayService relay) => Results.Text(relay.Metrics(), "text/plain; version=0.0.4"));
app.Run();
