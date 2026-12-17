using Microsoft.Extensions.Options;
using Rynda.Api.Alerts;
using Rynda.Push;

namespace Rynda.Api.Notifications;

internal sealed class NotificationOptions
{
    public bool Enabled { get; set; } = true;
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(45);
    public QuietHours? QuietHours { get; set; }
}

internal sealed class FirebaseOptions
{
    public string? ProjectId { get; set; }
    public string? ServiceAccountFile { get; set; }
}

public static class NotificationServices
{
    const string FirebaseHttp = "firebase-messaging";

    public static IServiceCollection AddNotifications(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<NotificationOptions>()
            .Bind(configuration.GetSection("Notifications"))
            .Validate(o => o.PollInterval >= TimeSpan.FromSeconds(1) && o.PollInterval <= TimeSpan.FromHours(1),
                Tr("Notifications:PollInterval должен быть от одной секунды до одного часа."))
            .ValidateOnStart();
        services.AddOptions<FirebaseOptions>().Bind(configuration.GetSection("Firebase"));
        services.AddSignalR();
        services.AddOptions<RelayOptions>().Bind(configuration.GetSection("Relay"));
        foreach (var name in new[] { FirebaseHttp, RelayClient.HttpClientName })
            services.AddHttpClient(name, c => { c.BaseAddress = FcmClient.Address; c.Timeout = TimeSpan.FromSeconds(15); })
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false }).RemoveAllLoggers();
        services.AddSingleton<IFirebaseAccessToken>(sp => new ServiceAccount(sp.GetRequiredService<IOptions<FirebaseOptions>>().Value.ServiceAccountFile,
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(FirebaseHttp), sp.GetRequiredService<TimeProvider>()));
        services.AddScoped(sp => new FcmClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(FirebaseHttp), sp.GetRequiredService<IFirebaseAccessToken>(),
            sp.GetRequiredService<IOptions<FirebaseOptions>>().Value.ProjectId, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<RelayClient>();
        services.AddSingleton<RelayState>();
        services.AddSingleton<PushRoute>();
        services.AddScoped<IPushSender, PushSender>();
        services.AddScoped<AlertStateChanges>();
        services.AddHostedService<AlertMonitor>();
        services.AddHostedService<NotificationDispatcher>();
        return services;
    }

    /* Токен не обязателен: Alertmanager на этом же сервере обычно без него */
    internal static bool WorkerEnabled(IOptions<NotificationOptions> options, IOptions<AlertmanagerOptions> source) =>
        options.Value.Enabled && !string.IsNullOrWhiteSpace(source.Value.Url);
}
