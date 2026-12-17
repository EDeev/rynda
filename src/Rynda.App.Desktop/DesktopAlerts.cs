using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Rynda.App.Services;
using Rynda.App.ViewModels;
using Rynda.Client;

namespace Rynda.App.Desktop;

static class DesktopAlerts
{
    public static void Attach(Window window, MainViewModel view, ClientOptions options, SettingsStore settings)
    {
        SessionConnector? connector = null;
        window.Opened += (_, _) =>
        {
            // Токен общий с экраном входа: свой файл окна или cli-token (см. DesktopTokenStore)
            var session = App.Services.GetRequiredService<AppSession>();
            ITokenStore tokens = App.Services.GetRequiredService<TokenHolder>();
            var current = connector = new SessionConnector(ct => RunAsync(window, view, options, settings, tokens, ct));

            var live = new LiveConnection(session, current, view.Incidents, () => tokens.Get() is not null);
            live.Attach();
            try { live.Start(); }
            catch (TokenStoreException e) { view.Status = e.Message; }   // входа ещё нет — ждём SignedIn
        };
        window.Activated += (_, _) => view.Incidents.ValidateSession();
        window.Closed += (_, _) =>
        {
            view.Incidents.Suspend();
            connector?.Dispose();
        };
    }

    static async Task RunAsync(Window window, MainViewModel view, ClientOptions options, SettingsStore settings,
        ITokenStore tokens, CancellationToken stop)
    {
        try
        {
            var history = view.Incidents.ConnectSessionAsync(tokens);
            if (!OperatingSystem.IsLinux())
            {
                await history;
                return;
            }

            await using var notifications = LinuxNotifications.TryCreate(eventId => Dispatcher.UIThread.Post(() =>
            {
                if (stop.IsCancellationRequested) return;
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Activate();
                _ = view.Incidents.OpenFromNotificationAsync(eventId);
            }));
            await Task.WhenAll(history, new AlertStream(options, tokens).ListenAsync(async received =>
            {
                var message = received.Here();
                if (stop.IsCancellationRequested) return;
                /* Настройки читаем при каждом сообщении: их меняют на экране, пока окно открыто */
                var decision = NotificationPolicy.Decide(message, settings.Load().Settings, DateTime.Now);
                if (decision == NotificationDecision.Drop) return;
                await Dispatcher.UIThread.InvokeAsync(() => view.Status = $"{message.Title}: {message.Body}");
                // Тихое — тоже уведомление, только без звука (иначе «критичные придут тихо» на Linux не приходили бы вовсе)
                if (notifications is not null) await notifications.ShowAsync(message, silent: decision == NotificationDecision.ShowSilently);
            }, state => Dispatcher.UIThread.Post(() =>
            {
                if (stop.IsCancellationRequested) return;
                if (state == AlertStreamState.SignInRequired) view.Incidents.EndSession();
                view.Status = state switch
                {
                    AlertStreamState.Connected => Tr("Уведомления в реальном времени подключены."),
                    AlertStreamState.Reconnecting => Tr("Связь прервана. Восстанавливаем подключение к уведомлениям."),
                    _ => Tr("Вход больше не действует. Войдите заново.")
                };
            }), stop));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (TokenStoreException e) { Dispatcher.UIThread.Post(() => view.Status = e.Message); }
    }
}
