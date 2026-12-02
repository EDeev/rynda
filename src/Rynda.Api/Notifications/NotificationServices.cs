using Microsoft.Extensions.Options;
using Rynda.Api.Alerts;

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
    public static IServiceCollection AddNotifications(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<NotificationOptions>()
            .Bind(configuration.GetSection("Notifications"))
            .Validate(o => o.PollInterval >= TimeSpan.FromSeconds(1) && o.PollInterval <= TimeSpan.FromHours(1),
                "Notifications:PollInterval должен быть от одной секунды до одного часа.")
            .ValidateOnStart();
        services.AddOptions<FirebaseOptions>().Bind(configuration.GetSection("Firebase"));
        services.AddSignalR();
        services.AddHttpClient(FcmSender.HttpClientName, c =>
        {
            c.BaseAddress = new Uri("https://fcm.googleapis.com/");
            c.Timeout = TimeSpan.FromSeconds(10);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<IFirebaseAccessToken, FirebaseServiceAccount>();
        services.AddScoped<IFcmSender, FcmSender>();
        services.AddScoped<AlertStateChanges>();
        services.AddHostedService<AlertMonitor>();
        services.AddHostedService<NotificationDispatcher>();
        return services;
    }

    internal static bool WorkerEnabled(IOptions<NotificationOptions> options, IOptions<AlertmanagerOptions> source) =>
        options.Value.Enabled && !string.IsNullOrWhiteSpace(source.Value.Url) && !string.IsNullOrWhiteSpace(source.Value.Token);
}
